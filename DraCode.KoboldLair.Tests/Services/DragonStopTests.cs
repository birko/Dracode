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
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A person stops a running Dragon reply (TASK-250, reversing TASK-187's "a running one cannot be stopped"): the reply's
/// model call and tools stop; the turn is kept as the person's message and Dragon's "Stopped by you before answering."
/// (in Dragon's context and, through OnResponse, the saved history) with the receipt of what ran before; and the
/// messages queued behind it are answered as usual. A timed-out turn now carries its receipt too.
/// </summary>
public class DragonStopTests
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
            return new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = $"reply to {last}" }] };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private class RecordingSocket : WebSocket
    {
        private readonly List<JsonElement> _sent = new();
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
            lock (_sent) _sent.Add(JsonDocument.Parse(Encoding.UTF8.GetString(buffer)).RootElement.Clone());
            return Task.CompletedTask;
        }

        public List<JsonElement> OfType(string type)
        {
            lock (_sent) return _sent.Where(m => m.GetProperty("type").GetString() == type).ToList();
        }
    }

    private static readonly TurnReceipt SageChanged = new(["Sage updated the specification"], [], []);

    private static DragonRequest Request(string message, DragonAgent dragon, WebSocket socket) => new()
    {
        RequestId = Guid.NewGuid().ToString(),
        SessionId = "s-1",
        Message = message,
        WebSocket = socket,
        CancellationTokenSource = new CancellationTokenSource(),
        QueuedAt = DateTime.UtcNow,
        Dragon = dragon,
        BuildReceipt = () => SageChanged,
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
    public async Task A_stop_ends_the_running_reply_keeps_the_turn_with_its_receipt_and_the_next_message_is_answered()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance);
        var saved = new List<string>();
        var running = Request("please hang", dragon, socket);
        running.OnResponse = (reply, _) => { lock (saved) saved.Add(reply); return Task.CompletedTask; };
        await queue.EnqueueAsync(running);
        await queue.EnqueueAsync(Request("and then this", dragon, socket));
        await WaitUntil(() => provider.HangsStarted == 1);

        (await queue.StopSessionReplyAsync("s-1")).Should().BeTrue("a reply was running");

        await WaitUntil(() => socket.OfType("dragon_message").Count >= 2);
        var stopped = socket.OfType("dragon_message")[0];
        stopped.GetProperty("message").GetString().Should().Be(DragonRequestQueue.StoppedNote);
        stopped.GetProperty("stopped").GetBoolean().Should().BeTrue();
        stopped.GetProperty("receipt").GetProperty("summary").GetString().Should().Contain("Sage updated the specification");
        socket.OfType("dragon_message")[1].GetProperty("message").GetString().Should().Be("reply to and then this",
            "a message queued behind the stopped one is answered as usual");
        provider.Cancelled.Should().Be(1, "the reply's model call was stopped");
        socket.OfType("error").Should().BeEmpty("a stop is not an error");

        saved.Should().Equal(DragonRequestQueue.StoppedNote);
        var turn = dragon.Conversation.Select(m => (m.Role, Text: m.GetText())).ToList();
        turn.Should().ContainInOrder(("user", "please hang"), ("assistant", DragonRequestQueue.StoppedNote));
        turn.Should().ContainInOrder(("user", "and then this"), ("assistant", "reply to and then this"));
    }

    [Fact]
    public async Task Stopping_with_nothing_running_does_nothing()
    {
        var dragon = new DragonAgent(new HangProvider(), new AgentOptions { Verbose = false });
        using var queue = new DragonRequestQueue(NullLogger.Instance);

        (await queue.StopSessionReplyAsync("s-1")).Should().BeFalse();
        (await queue.StopSessionReplyAsync("unknown")).Should().BeFalse();
        _ = dragon;
    }

    [Fact]
    public async Task A_timed_out_turn_carries_the_receipt_of_what_ran_before()
    {
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        using var queue = new DragonRequestQueue(NullLogger.Instance, requestTimeoutSeconds: 1);

        await queue.EnqueueAsync(Request("please hang", dragon, socket));

        await WaitUntil(() => socket.OfType("error").Count == 1);
        var error = socket.OfType("error")[0];
        error.GetProperty("errorType").GetString().Should().Be("timeout");
        error.GetProperty("receipt").GetProperty("summary").GetString().Should().Contain("Sage updated the specification",
            "changes made before the time limit are reported");
    }

    private sealed class ClosedSocket : RecordingSocket { public override WebSocketState State => WebSocketState.Closed; }

    [Theory]
    [InlineData("answered")]
    [InlineData("not delivered")]
    [InlineData("stopped")]
    [InlineData("timed out")]
    [InlineData("session ended")]
    [InlineData("server stopping")]
    public async Task Every_turn_ends_once_whatever_became_of_its_reply(string how)
    {
        // TASK-374: what follows a turn (registering the specification it wrote) ran only once its reply was delivered
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var queue = new DragonRequestQueue(NullLogger.Instance, requestTimeoutSeconds: how == "timed out" ? 1 : 600);
        var ended = 0;
        var answers = how is "answered" or "not delivered";
        var request = Request(answers ? "hello" : "please hang", dragon, how == "not delivered" ? new ClosedSocket() : new RecordingSocket());
        request.OnTurnEnded = () => { Interlocked.Increment(ref ended); return Task.CompletedTask; };

        await queue.EnqueueAsync(request);
        if (!answers)
            await WaitUntil(() => provider.HangsStarted == 1);
        if (how == "stopped")
            await queue.StopSessionReplyAsync("s-1");
        if (how == "session ended")
            await queue.EndSessionAsync("s-1");
        if (how == "server stopping")
        {
            queue.Dispose();
            ended.Should().Be(1, "the server's stop waits for it");
        }

        await WaitUntil(() => request.IsProcessed);
        ended.Should().Be(1);
        queue.Dispose();
    }
}
