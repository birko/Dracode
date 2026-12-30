using System.Net.WebSockets;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Server.Services;

namespace DraCode.KoboldLair.Server.Models.Dragon
{
    /// <summary>
    /// Represents a pending Dragon request to be processed asynchronously
    /// </summary>
    public class DragonRequest
    {
        public required string RequestId { get; init; }
        public required string SessionId { get; init; }
        public required string Message { get; init; }
        public required System.Net.WebSockets.WebSocket WebSocket { get; init; }

        /// <summary>The session's connection of now, when it can change while the request runs (a reconnect, TASK-379).</summary>
        public Func<System.Net.WebSockets.WebSocket>? CurrentSocket { get; init; }

        /// <summary>Where the request's messages go: <see cref="CurrentSocket"/>, else the connection it came on.</summary>
        public System.Net.WebSockets.WebSocket Socket => CurrentSocket?.Invoke() ?? WebSocket;

        public required CancellationTokenSource CancellationTokenSource { get; init; }
        public required DateTime QueuedAt { get; init; }
        public required DragonAgent Dragon { get; init; }

        /// <summary>
        /// The trace the request was made in (the /dragon connection's), which its reply runs under (TASK-124). Taken
        /// when the request is created.
        /// </summary>
        public System.Diagnostics.ActivityContext TraceParent { get; init; } = System.Diagnostics.Activity.Current?.Context ?? default;

        /// <summary>
        /// Optional callback for status updates during processing
        /// </summary>
        public Action<string, string>? StatusCallback { get; set; }

        /// <summary>
        /// Called once at the end of every turn that ran, after its reply or error was sent, and also when nobody received it,
        /// the turn failed, was stopped or timed out, or its session ended (TASK-374): a new specification it wrote becomes
        /// a project here.
        /// </summary>
        public Func<Task>? OnTurnEnded { get; set; }

        /// <summary>
        /// Called with Dragon's final reply (and whether it was streamed) before the reply is sent, so the session's
        /// history holds it even when the client has gone (TASK-151).
        /// </summary>
        public Func<string, bool, Task>? OnResponse { get; set; }

        /// <summary>Called when the request starts to run, before Dragon is asked (TASK-234: a new turn's ledger).</summary>
        public Action? OnStarted { get; set; }

        /// <summary>
        /// What the reply did and the read outputs behind it (TASK-234), set by <see cref="OnResponse"/> and sent with the
        /// reply as <c>receipt</c> and <c>sources</c>.
        /// </summary>
        public DraCode.KoboldLair.Services.TurnReceipt? Receipt { get; set; }

        /// <summary>
        /// Builds the receipt of what the turn's tools did so far (TASK-250), for a turn that ends without Dragon's reply: a
        /// stopped one, whose receipt goes with the "stopped" note, and a timed-out one, whose receipt goes with the error.
        /// </summary>
        public Func<DraCode.KoboldLair.Services.TurnReceipt?>? BuildReceipt { get; set; }

        /// <summary>
        /// Whether this request has been processed
        /// </summary>
        public bool IsProcessed { get; set; }

        /// <summary>
        /// Whether this request was cancelled
        /// </summary>
        public bool IsCancelled => CancellationTokenSource.IsCancellationRequested;

        /// <summary>Cancelled for running past the queue's time budget (TASK-249): the person is told so.</summary>
        internal bool TimedOut { get; set; }

        /// <summary>The person stopped this reply while it ran (TASK-250).</summary>
        internal bool StoppedByPerson { get; set; }

        /// <summary>Cancelled because its session ended (TASK-249): nobody is listening, so nothing is sent.</summary>
        internal bool SessionEnded { get; set; }

        /// <summary>
        /// Completes when the queue is done with this request — answered, failed, timed out or skipped as cancelled. The
        /// session's next request starts after it (TASK-187).
        /// </summary>
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Result of a Dragon request processing
    /// </summary>
    public class DragonRequestResult
    {
        public required string RequestId { get; init; }
        public required string SessionId { get; init; }
        public required string Response { get; init; }
        public bool IsStreamed { get; init; }
        public bool Success { get; init; }
        public string? ErrorType { get; init; }
        public string? ErrorMessage { get; init; }
        public DateTime ProcessedAt { get; init; }
        public TimeSpan ProcessingDuration { get; init; }

        public static DragonRequestResult SuccessResult(string requestId, string sessionId, string response, bool isStreamed, TimeSpan duration) =>
            new()
            {
                RequestId = requestId,
                SessionId = sessionId,
                Response = response,
                IsStreamed = isStreamed,
                Success = true,
                ProcessedAt = DateTime.UtcNow,
                ProcessingDuration = duration
            };

        public static DragonRequestResult ErrorResult(string requestId, string sessionId, string errorType, string errorMessage, TimeSpan duration) =>
            new()
            {
                RequestId = requestId,
                SessionId = sessionId,
                Response = "",
                Success = false,
                ErrorType = errorType,
                ErrorMessage = errorMessage,
                ProcessedAt = DateTime.UtcNow,
                ProcessingDuration = duration
            };
    }

    /// <summary>
    /// Status update sent during Dragon request processing
    /// </summary>
    public class DragonStatusUpdate
    {
        public required string RequestId { get; init; }
        public required string SessionId { get; init; }
        public required string StatusType { get; init; }
        public required string Message { get; init; }
        public DateTime Timestamp { get; init; } = DateTime.UtcNow;

        // Status types: "thinking", "delegating", "processing", "complete"
        public const string STATUS_THINKING = "thinking";
        public const string STATUS_DELEGATING = "delegating";
        public const string STATUS_PROCESSING = "processing";
        public const string STATUS_COMPLETE = "complete";
        public const string STATUS_ERROR = "error";
    }
}
