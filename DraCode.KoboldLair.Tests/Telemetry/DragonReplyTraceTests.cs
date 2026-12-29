using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Server.Models.Dragon;
using DraCode.KoboldLair.Server.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Telemetry;

/// <summary>
/// A Dragon reply is traced under the request that asked for it (TASK-124). The queue's workers were started inside the
/// first /dragon connection, so every later reply's model call was filed under that first connection's trace, found
/// in the Aspire dashboard. Each reply is now a "dragon reply" span whose parent is the trace its request was made in.
/// </summary>
[Collection("process-wide activity listeners")] // one listens to every source, the other checks nobody does
public class DragonReplyTraceTests
{
    /// <summary>Records the trace each model call runs in.</summary>
    private sealed class TraceRecordingProvider : ILlmProvider
    {
        public readonly ConcurrentQueue<ActivityTraceId?> Traces = new();
        public string Name => "trace";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Traces.Enqueue(Activity.Current?.TraceId);
            return Task.FromResult(new LlmResponse { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "ok" }] });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NullSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken c) => throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken c) => Task.CompletedTask;
    }

    private static readonly ActivitySource Connections = new("Test.Connections");

    [Fact]
    public async Task A_request_made_outside_any_trace_is_not_filed_under_the_first_connection()
    {
        var replies = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.OperationName == "dragon reply") replies.Enqueue(a); },
        };
        ActivitySource.AddActivityListener(listener);
        var provider = new TraceRecordingProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });

        DragonRequestQueue queue;
        ActivityTraceId first;
        using (var connection = Connections.StartActivity("first connection"))
        {
            first = connection!.TraceId;
            queue = new DragonRequestQueue(NullLogger.Instance);
        }
        using var _ = queue;

        Activity.Current.Should().BeNull();
        var sessionId = Guid.NewGuid().ToString("N");
        await queue.EnqueueAsync(new DragonRequest
        {
            RequestId = Guid.NewGuid().ToString(), SessionId = sessionId, Message = "hello", WebSocket = new NullSocket(),
            CancellationTokenSource = new CancellationTokenSource(), QueuedAt = DateTime.UtcNow, Dragon = dragon,
        });

        var until = DateTime.UtcNow.AddSeconds(15);
        while (provider.Traces.IsEmpty && DateTime.UtcNow < until) await Task.Delay(20);

        provider.Traces.Should().ContainSingle().Which.Should().NotBe(first, "a worker never carries the trace it was started in");
    }

    [Fact]
    public async Task A_reply_runs_in_the_trace_of_the_request_that_asked_not_of_the_first_connection()
    {
        var replies = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.OperationName == "dragon reply") replies.Enqueue(a); },
        };
        ActivitySource.AddActivityListener(listener);
        var provider = new TraceRecordingProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });

        // the queue is created on the first connection, as the server's DI does
        DragonRequestQueue queue;
        using (Connections.StartActivity("first connection"))
            queue = new DragonRequestQueue(NullLogger.Instance);
        using var _ = queue;

        ActivityTraceId asking;
        using (var request = Connections.StartActivity("later connection"))
        {
            asking = request!.TraceId;
            await queue.EnqueueAsync(new DragonRequest
            {
                RequestId = Guid.NewGuid().ToString(), SessionId = "s-1", Message = "hello", WebSocket = new NullSocket(),
                CancellationTokenSource = new CancellationTokenSource(), QueuedAt = DateTime.UtcNow, Dragon = dragon,
            });
        }

        var until = DateTime.UtcNow.AddSeconds(15);
        while (!replies.Any(r => r.TraceId == asking) && DateTime.UtcNow < until) await Task.Delay(20);

        provider.Traces.Should().ContainSingle().Which.Should().Be(asking, "the model call belongs to the request that asked for it");
        // other tests' replies run at the same time; this request's is the one in its trace
        var reply = replies.Where(r => r.TraceId == asking).Should().ContainSingle().Subject;
        reply.Source.Name.Should().StartWith("DraCode.", "ServiceDefaults exports DraCode's sources");
    }
}
