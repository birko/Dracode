using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Server.Models.Dragon;
using DraCode.KoboldLair.Server.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A running Dragon reply is stopped (TASK-249) when it runs past its time budget (it says so, and the next message is
/// answered), when the server stops, or when its session ends; the token reaches Dragon's run and, through TASK-079's
/// chain, its model call. A person's cancel command still drops only waiting messages (TASK-187).
/// </summary>
public class DragonReplyCancellationTests
{
    /// <summary>Hangs on a message containing "hang" until its token is cancelled; answers anything else at once.</summary>
    private sealed class HangProvider : ILlmProvider
    {
        public int Cancelled;
        public int HangsStarted;
        public string Name => "hang";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            var last = messages.Last(m => m.Role == "user").GetText();
            if (last.Contains("hang"))
            {
                Interlocked.Increment(ref HangsStarted);
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            }
            if (last.Contains("slowly"))
                await Task.Delay(300, cancellationToken); // takes a moment, as a real model does
            return new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = $"reply to {last}" }] };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingSocket : WebSocket
    {
        public readonly List<JsonElement> Sent = new();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken c) => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken c)
        {
            lock (Sent) Sent.Add(JsonDocument.Parse(Encoding.UTF8.GetString(buffer)).RootElement.Clone());
            return Task.CompletedTask;
        }

        public List<JsonElement> OfType(string type)
        {
            lock (Sent) return Sent.Where(m => m.GetProperty("type").GetString() == type).ToList();
        }

        public List<string> Replies() => OfType("dragon_message").Select(m => m.GetProperty("message").GetString()!).ToList();
    }

    private static DragonRequest Request(string sessionId, string message, DragonAgent dragon, WebSocket socket) => new()
    {
        RequestId = Guid.NewGuid().ToString(),
        SessionId = sessionId,
        Message = message,
        WebSocket = socket,
        CancellationTokenSource = new CancellationTokenSource(),
        QueuedAt = DateTime.UtcNow,
        Dragon = dragon,
    };

    private static async Task WaitUntil(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(until, "the condition should hold within {0} s", seconds);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_reply_past_its_time_budget_is_stopped_says_so_and_the_next_message_is_answered()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance, requestTimeoutSeconds: 1);

        await queue.EnqueueAsync(Request("s-1", "please hang", dragon, socket));
        await queue.EnqueueAsync(Request("s-1", "and then this", dragon, socket));

        (await queue.WaitForSessionIdleAsync("s-1", TimeSpan.FromSeconds(10))).Should().BeTrue("the hanging reply was stopped");
        provider.Cancelled.Should().Be(1, "the model call itself got the cancellation");
        socket.OfType("error").Should().ContainSingle().Which.GetProperty("message").GetString()
            .Should().Contain("time limit");
        socket.Replies().Should().Equal("reply to and then this");
    }

    [Fact]
    public async Task With_no_time_budget_a_reply_is_never_cut_short()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance, requestTimeoutSeconds: 0);

        await queue.EnqueueAsync(Request("s-1", "answer this slowly", dragon, socket));

        (await queue.WaitForSessionIdleAsync("s-1", TimeSpan.FromSeconds(10))).Should().BeTrue();
        socket.Replies().Should().Equal("reply to answer this slowly");
        socket.OfType("error").Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_the_server_stops_a_running_reply_and_sends_nothing()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        var queue = new DragonRequestQueue(NullLogger.Instance);
        await queue.EnqueueAsync(Request("s-1", "please hang", dragon, socket));
        await WaitUntil(() => provider.HangsStarted == 1);
        int sentBefore;
        lock (socket.Sent) sentBefore = socket.Sent.Count;

        queue.Dispose();

        await WaitUntil(() => provider.Cancelled == 1, seconds: 5);
        await Task.Delay(200);
        lock (socket.Sent) socket.Sent.Count.Should().Be(sentBefore, "nothing is sent once the server is stopping");
    }

    [Fact]
    public async Task Ending_a_session_stops_its_running_reply_and_drops_its_waiting_ones_only()
    {
        var provider = new HangProvider();
        var gone = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var other = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var goneSocket = new RecordingSocket();
        var otherSocket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance);
        await queue.EnqueueAsync(Request("gone", "please hang", gone, goneSocket));
        await queue.EnqueueAsync(Request("gone", "never answered", gone, goneSocket));
        await WaitUntil(() => provider.HangsStarted == 1);

        await queue.EndSessionAsync("gone");
        await queue.EnqueueAsync(Request("other", "still here", other, otherSocket));

        (await queue.WaitForSessionIdleAsync("gone", TimeSpan.FromSeconds(10))).Should().BeTrue();
        provider.Cancelled.Should().Be(1);
        goneSocket.Replies().Should().BeEmpty("a session that ended gets no reply");
        (await queue.WaitForSessionIdleAsync("other", TimeSpan.FromSeconds(10))).Should().BeTrue();
        otherSocket.Replies().Should().Equal("reply to still here");
    }

    [Fact]
    public async Task A_persons_cancel_command_still_leaves_the_running_reply_alone()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance, requestTimeoutSeconds: 2);
        await queue.EnqueueAsync(Request("s-1", "please hang", dragon, socket));
        await WaitUntil(() => provider.HangsStarted == 1);

        await queue.CancelSessionRequestAsync("s-1");
        await Task.Delay(500);

        provider.Cancelled.Should().Be(0, "TASK-187: the cancel command does not stop a running reply");
    }
}
