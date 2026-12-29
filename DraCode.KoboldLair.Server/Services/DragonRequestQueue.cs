using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DraCode.KoboldLair.Server.Models.Dragon;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// Non-blocking request queue for Dragon agent processing.
    /// Processes Dragon requests asynchronously on worker threads, preventing WebSocket blocking.
    /// </summary>
    public class DragonRequestQueue : IDisposable
    {
        private static readonly JsonSerializerOptions s_writeOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        /// <summary>Dragon's replies, one span each (TASK-124); ServiceDefaults exports every "DraCode.*" source.</summary>
        public static readonly ActivitySource Telemetry = new("DraCode.KoboldLair.Dragon");

        /// <summary>Dragon's line for a reply the person stopped (TASK-250), kept in the conversation and the saved history.</summary>
        public const string StoppedNote = "Stopped by you before answering.";

        private readonly ILogger _logger;
        private readonly Channel<DragonRequest> _requestChannel;
        private readonly ConcurrentDictionary<string, DragonRequest> _activeRequests;
        /// <summary>Requests enqueued and not yet finished or skipped, waiting or running (TASK-151).</summary>
        private readonly ConcurrentDictionary<string, DragonRequest> _pending = new();
        /// <summary>Each session's newest request, which the session's next request waits for (TASK-187).</summary>
        private readonly Dictionary<string, DragonRequest> _lastBySession = new();
        private readonly SemaphoreSlim _concurrencyLimiter;
        private readonly Task _processingTask;
        private readonly CancellationTokenSource _shutdownCts;
        private readonly int _maxConcurrentRequests;
        private readonly TimeSpan _requestTimeout;
        private bool _disposed;
        /// <summary>Set first in <see cref="Dispose"/>: from then on nothing is sent on a request's socket (TASK-181).</summary>
        private volatile bool _stopping;

        // Statistics
        private long _totalRequestsProcessed;
        private long _totalRequestsCancelled;
        private long _totalRequestsErrored;
        private DateTime _lastStatisticsReport = DateTime.UtcNow;

        public DragonRequestQueue(
            ILogger logger,
            int maxConcurrentRequests = 5,
            int requestTimeoutSeconds = 600)
        {
            _logger = logger;
            _maxConcurrentRequests = maxConcurrentRequests;
            // A reply running past it is stopped and the person told so (TASK-249); 0 means no limit
            _requestTimeout = requestTimeoutSeconds > 0 ? TimeSpan.FromSeconds(requestTimeoutSeconds) : Timeout.InfiniteTimeSpan;
            _concurrencyLimiter = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
            _shutdownCts = new CancellationTokenSource();

            // Create an unbounded channel for requests
            _requestChannel = Channel.CreateUnbounded<DragonRequest>(new UnboundedChannelOptions
            {
                SingleReader = false, // Allow multiple readers for parallel processing
                SingleWriter = true   // Single writer (the enqueue method)
            });

            _activeRequests = new ConcurrentDictionary<string, DragonRequest>();

            // Start processing tasks
            // Started outside whatever request created the queue: workers that inherited its trace filed every later
            // reply under that first connection (TASK-124). Each reply runs under its own request's trace instead.
            using (ExecutionContext.SuppressFlow())
                _processingTask = Task.Run(() => StartProcessingAsync(_shutdownCts.Token));

            _logger.LogInformation("DragonRequestQueue initialized: MaxConcurrent={Max}, Timeout={Timeout}s",
                maxConcurrentRequests, requestTimeoutSeconds);
        }

        /// <summary>
        /// Enqueues a Dragon request for asynchronous processing. A session's requests run one at a time, in the order
        /// they came (TASK-187): one sent while the session's previous request is still waiting or running is taken up
        /// when that one finishes. Sending a message never cancels the one before it; they share one Dragon and its
        /// conversation, so two at once would each answer without the other.
        /// </summary>
        public async Task<string> EnqueueAsync(DragonRequest request)
        {
            _pending[request.RequestId] = request;

            DragonRequest? previous;
            lock (_lastBySession)
            {
                _lastBySession.TryGetValue(request.SessionId, out previous);
                _lastBySession[request.SessionId] = request;
            }

            if (previous == null || previous.Finished.Task.IsCompleted)
            {
                await _requestChannel.Writer.WriteAsync(request);
            }
            else
            {
                // No worker waits for it: the request joins the channel when the session's previous one is done
                _ = previous.Finished.Task.ContinueWith(_ => _requestChannel.Writer.TryWrite(request), TaskScheduler.Default);
                _logger.LogInformation("[DragonRequest] WAITING {RequestId} | Session {SessionId} is still answering {Previous}",
                    request.RequestId, request.SessionId, previous.RequestId);
            }

            _logger.LogDebug("Request enqueued: {RequestId} for session {SessionId}",
                request.RequestId, request.SessionId);

            return request.RequestId;
        }

        /// <summary>
        /// Cancels a session's requests that have not started (the explicit cancel command). A request already running
        /// is left to finish: a person's cancel never stops a running reply (TASK-187). <see cref="EndSessionAsync"/> does.
        /// </summary>
        public Task<bool> CancelSessionRequestAsync(string sessionId)
        {
            var cancelled = false;
            foreach (var request in _pending.Values.Where(r => r.SessionId == sessionId && !_activeRequests.ContainsKey(r.RequestId)))
            {
                try
                {
                    request.CancellationTokenSource.Cancel();
                    cancelled = true;
                    Interlocked.Increment(ref _totalRequestsCancelled);
                }
                catch (ObjectDisposedException)
                {
                    // Finished meanwhile
                }
            }
            if (cancelled)
                _logger.LogDebug("Cancelled waiting requests for session: {SessionId}", sessionId);
            return Task.FromResult(cancelled);
        }

        /// <summary>
        /// The person stops the session's running reply (TASK-250): its model call, tools and council members stop (TASK-079;
        /// a write in progress finishes first), the turn is kept as their message and <see cref="StoppedNote"/> with the
        /// receipt of what ran, and the messages queued behind it are answered as usual. False when no reply is running.
        /// </summary>
        public Task<bool> StopSessionReplyAsync(string sessionId)
        {
            var stopped = false;
            foreach (var request in _activeRequests.Values.Where(r => r.SessionId == sessionId && !r.IsProcessed))
            {
                request.StoppedByPerson = true;
                try
                {
                    request.CancellationTokenSource.Cancel();
                    stopped = true;
                }
                catch (ObjectDisposedException)
                {
                    // Finished meanwhile
                }
            }
            if (stopped)
                _logger.LogInformation("The person stopped the running reply of session {SessionId}", sessionId);
            return Task.FromResult(stopped);
        }

        /// <summary>
        /// The session ended (cleaned up after its inactivity, TASK-249): its waiting requests are dropped and its running
        /// reply is stopped, its model call and tools with it. Nothing more is sent to it.
        /// </summary>
        public Task EndSessionAsync(string sessionId)
        {
            foreach (var request in _pending.Values.Where(r => r.SessionId == sessionId))
            {
                request.SessionEnded = true;
                try
                {
                    request.CancellationTokenSource.Cancel();
                    Interlocked.Increment(ref _totalRequestsCancelled);
                }
                catch (ObjectDisposedException)
                {
                    // Finished meanwhile
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Gets the current number of queued requests
        /// </summary>
        public int QueuedCount => _activeRequests.Count;

        /// <summary>
        /// Completes once the session has no request waiting or running, or after <paramref name="timeout"/>; false
        /// on timeout (TASK-151). A running request cannot be stopped (Dragon's call takes no cancellation), and when
        /// it ends it rewrites Dragon's conversation, so a project switch waits for it.
        /// </summary>
        public async Task<bool> WaitForSessionIdleAsync(string sessionId, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (_pending.Values.Any(r => r.SessionId == sessionId))
            {
                if (DateTime.UtcNow >= deadline)
                    return false;
                await Task.Delay(50);
            }
            return true;
        }

        /// <summary>
        /// Gets statistics about the request queue
        /// </summary>
        public QueueStatistics GetStatistics()
        {
            return new QueueStatistics
            {
                ActiveRequests = _activeRequests.Count,
                TotalProcessed = Interlocked.Read(ref _totalRequestsProcessed),
                TotalCancelled = Interlocked.Read(ref _totalRequestsCancelled),
                TotalErrored = Interlocked.Read(ref _totalRequestsErrored),
                MaxConcurrency = _maxConcurrentRequests,
                AvailableSlots = _concurrencyLimiter.CurrentCount
            };
        }

        /// <summary>
        /// Starts the background processing loop
        /// </summary>
        private async Task StartProcessingAsync(CancellationToken shutdownToken)
        {
            _logger.LogInformation("DragonRequestQueue processing started");

            // Start multiple worker tasks for parallel processing
            var workers = new List<Task>();
            for (int i = 0; i < _maxConcurrentRequests; i++)
            {
                workers.Add(ProcessRequestsWorkerAsync(shutdownToken));
            }

            // Wait for all workers to complete
            await Task.WhenAll(workers);

            _logger.LogInformation("DragonRequestQueue processing stopped");
        }

        /// <summary>
        /// Worker task that processes requests from the channel
        /// </summary>
        private async Task ProcessRequestsWorkerAsync(CancellationToken shutdownToken)
        {
            try
            {
                await ProcessRequestsAsync(shutdownToken);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                // Dispose stopped the queue: the worker ends, it does not fail (TASK-181)
            }
        }

        private async Task ProcessRequestsAsync(CancellationToken shutdownToken)
        {
            await foreach (var request in _requestChannel.Reader.ReadAllAsync(shutdownToken))
            {
                // Check if request was already cancelled
                if (request.IsCancelled)
                {
                    _logger.LogDebug("Skipping cancelled request: {RequestId}", request.RequestId);
                    Finish(request);
                    continue;
                }

                // Log queue wait time for debugging
                var queueWaitTime = DateTime.UtcNow - request.QueuedAt;
                _logger.LogInformation("[DragonRequest] QUEUE {RequestId} | Wait: {WaitMs}ms before processing",
                    request.RequestId, queueWaitTime.TotalMilliseconds.ToString("F0"));
                if (queueWaitTime.TotalSeconds > 1)
                {
                    _logger.LogWarning("[DragonRequest] QUEUE DELAY {RequestId} | Waited {WaitTime}s in queue",
                        request.RequestId, queueWaitTime.TotalSeconds.ToString("F2"));
                }

                // Wait for concurrency slot
                var slotWaitStart = DateTime.UtcNow;
                await _concurrencyLimiter.WaitAsync(shutdownToken);
                var slotWaitTime = DateTime.UtcNow - slotWaitStart;
                if (slotWaitTime.TotalMilliseconds > 0)
                {
                    _logger.LogDebug("[DragonRequest] CONCURRENCY {RequestId} | Slot wait: {WaitMs}ms",
                        request.RequestId, slotWaitTime.TotalMilliseconds.ToString("F0"));
                }
                if (slotWaitTime.TotalSeconds > 1)
                {
                    _logger.LogWarning("[DragonRequest] CONCURRENCY DELAY {RequestId} | Waited {WaitTime}s for slot",
                        request.RequestId, slotWaitTime.TotalSeconds.ToString("F2"));
                }

                try
                {
                    // Add to active requests
                    _activeRequests[request.RequestId] = request;

                    // Process with timeout
                    var processingTask = ProcessRequestAsync(request);
                    var timeoutTask = Task.Delay(_requestTimeout, shutdownToken); // InfiniteTimeSpan: no budget
                    var completedTask = await Task.WhenAny(processingTask, timeoutTask);

                    if (completedTask == timeoutTask && shutdownToken.IsCancellationRequested)
                    {
                        // The queue is being disposed: Dispose cancelled the request, so the reply stops (TASK-249) and
                        // sends nothing (_stopping). The worker waits a little for it, within Dispose's own wait: what
                        // the turn wrote is still registered (TASK-374).
                        await Task.WhenAny(processingTask, Task.Delay(TimeSpan.FromSeconds(4)));
                        _ = processingTask.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                    }
                    else if (completedTask == timeoutTask)
                    {
                        _logger.LogWarning("Request timeout: {RequestId} after {Timeout}s",
                            request.RequestId, _requestTimeout.TotalSeconds);
                        // The reply is stopped, its model call and tools with it (TASK-249), and the person told so
                        request.TimedOut = true;
                        request.CancellationTokenSource.Cancel();
                        await processingTask.ContinueWith(_ => { }); // it ends promptly now that it is cancelled
                    }
                    else
                    {
                        await processingTask;
                    }

                    // Log statistics periodically
                    await LogStatisticsIfNeededAsync();
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("Request processing cancelled: {RequestId}", request.RequestId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing request: {RequestId}", request.RequestId);
                    Interlocked.Increment(ref _totalRequestsErrored);
                }
                finally
                {
                    // Remove from active requests
                    _activeRequests.TryRemove(request.RequestId, out _);
                    _concurrencyLimiter.Release();
                    Finish(request);
                }
            }
        }

        /// <summary>The queue is done with a request: forget it, and let the session's next one start.</summary>
        private void Finish(DragonRequest request)
        {
            _pending.TryRemove(request.RequestId, out _);
            lock (_lastBySession)
            {
                if (_lastBySession.TryGetValue(request.SessionId, out var last) && last == request)
                    _lastBySession.Remove(request.SessionId);
            }
            request.CancellationTokenSource.Dispose();
            request.Finished.TrySetResult();
        }

        /// <summary>
        /// Extracts agent name from delegation message
        /// </summary>
        private static string? ExtractAgentName(string message)
        {
            if (string.IsNullOrEmpty(message))
                return null;

            // Look for patterns like "Sage", "Seeker", "Sentinel", "Warden"
            var agents = new[] { "Sage", "Seeker", "Sentinel", "Warden" };
            foreach (var agent in agents)
            {
                if (message.Contains(agent, StringComparison.OrdinalIgnoreCase))
                    return agent;
            }
            return null;
        }

        /// <summary>
        /// Processes a single Dragon request with detailed latency tracking
        /// </summary>
        private async Task ProcessRequestAsync(DragonRequest request)
        {
            using var activity = Telemetry.StartActivity("dragon reply", ActivityKind.Internal, request.TraceParent);
            activity?.SetTag("dracode.dragon.session", request.SessionId);
            var startTime = DateTime.UtcNow;
            string? response = null;
            bool isStreamed = false;
            bool success = false;
            bool stopped = false;
            string? errorType = null;
            string? errorMessage = null;

            // Latency tracking
            var latencyTracker = new LatencyTracker();

            try
            {
                request.OnStarted?.Invoke();
                _logger.LogInformation("[DragonRequest] START {RequestId} | Session: {SessionId} | Message: {MessagePreview}",
                    request.RequestId, request.SessionId,
                    request.Message.Length > 50 ? request.Message.Substring(0, 50) + "..." : request.Message);

                // Send initial status
                var statusStart = DateTime.UtcNow;
                await SendStatusAsync(request, DragonStatusUpdate.STATUS_THINKING, "Processing your request...");
                latencyTracker.TrackOperation("InitialStatus", DateTime.UtcNow - statusStart);

                // Set status callback for progress updates with latency tracking
                var delegationStart = DateTime.UtcNow;
                string? currentAgent = "Dragon";
                int llmCallCount = 0;

                request.StatusCallback = async (statusType, message) =>
                {
                    // Track delegation latency
                    if (statusType == "delegation_start")
                    {
                        currentAgent = ExtractAgentName(message) ?? "Unknown";
                        delegationStart = DateTime.UtcNow;
                        _logger.LogDebug("[DragonRequest] {RequestId} | Delegating to {Agent} | Reason: {Message}",
                            request.RequestId, currentAgent, message);
                    }
                    else if (statusType == "delegation_complete")
                    {
                        var delegationDuration = DateTime.UtcNow - delegationStart;
                        latencyTracker.TrackDelegation(currentAgent, delegationDuration);
                        _logger.LogInformation("[DragonRequest] {RequestId} | {Agent} completed in {Duration}ms",
                            request.RequestId, currentAgent, delegationDuration.TotalMilliseconds.ToString("F0"));
                    }
                    else if (statusType == "llm_call_start")
                    {
                        llmCallCount++;
                        _logger.LogDebug("[DragonRequest] {RequestId} | LLM call #{Count} starting for {Agent}",
                            request.RequestId, llmCallCount, currentAgent);
                    }
                    else if (statusType == "llm_call_complete")
                    {
                        _logger.LogDebug("[DragonRequest] {RequestId} | LLM call #{Count} completed for {Agent}",
                            request.RequestId, llmCallCount, currentAgent);
                    }

                    await SendStatusAsync(request, statusType, message);
                };

                // Process the Dragon request
                var dragonStart = DateTime.UtcNow;
                response = await request.Dragon.ContinueSessionAsync(request.Message,
                    cancellationToken: request.CancellationTokenSource.Token);
                var dragonDuration = DateTime.UtcNow - dragonStart;
                latencyTracker.TrackOperation("DragonProcessing", dragonDuration);

                isStreamed = request.Dragon.ConversationMessageCount > 0; // Approximation
                success = true;

                var totalDuration = DateTime.UtcNow - startTime;

                // Log detailed latency breakdown
                _logger.LogInformation("[DragonRequest] COMPLETE {RequestId} | Total: {Total}ms | Dragon: {Dragon}ms | LLM Calls: {LLMCount} | Delegations: {Delegations}",
                    request.RequestId,
                    totalDuration.TotalMilliseconds.ToString("F0"),
                    dragonDuration.TotalMilliseconds.ToString("F0"),
                    llmCallCount,
                    latencyTracker.GetDelegationSummary());

                // Log warning if request took too long
                if (totalDuration.TotalSeconds > 60)
                {
                    _logger.LogWarning("[DragonRequest] SLOW {RequestId} | Total: {Total}s | Breakdown: {Breakdown}",
                        request.RequestId,
                        totalDuration.TotalSeconds.ToString("F1"),
                        latencyTracker.GetDetailedBreakdown());
                }
            }
            catch (HttpRequestException ex)
            {
                errorType = "llm_connection";
                errorMessage = $"Failed to connect to LLM provider: {ex.Message}";
                _logger.LogError(ex, "LLM connection error for request: {RequestId}", request.RequestId);
            }
            catch (OperationCanceledException) when (request.StoppedByPerson && !request.TimedOut && !request.SessionEnded)
            {
                stopped = true;
                _logger.LogInformation("Request stopped by the person: {RequestId}", request.RequestId);
            }
            catch (OperationCanceledException) when (request.TimedOut)
            {
                request.Receipt ??= request.BuildReceipt?.Invoke();
                errorType = "timeout";
                errorMessage = $"Dragon's reply ran past its time limit ({Describe(_requestTimeout)}) and was stopped. " +
                               "Ask again, or ask for a smaller step.";
                _logger.LogWarning("Request stopped at its time limit: {RequestId}", request.RequestId);
            }
            catch (OperationCanceledException)
            {
                errorType = "cancelled";
                errorMessage = "Request was cancelled";
                _logger.LogDebug("Request cancelled: {RequestId}", request.RequestId);
            }
            catch (Exception ex)
            {
                errorType = "general";
                errorMessage = ex.Message;
                _logger.LogError(ex, "Error processing request: {RequestId}", request.RequestId);
            }
            finally
            {
                var duration = DateTime.UtcNow - startTime;

                if (request.SessionEnded)
                {
                    // Its session is gone: nobody is listening
                    await TurnEndedAsync(request);
                }
                else if (stopped)
                {
                    // The turn is kept as the person's message and the note, with the receipt of what ran before the stop
                    request.Receipt ??= request.BuildReceipt?.Invoke();
                    request.Dragon.RecordStoppedTurn(request.Message, StoppedNote);
                    if (request.OnResponse != null)
                    {
                        try
                        {
                            await request.OnResponse(StoppedNote, false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error in OnResponse for stopped request: {RequestId}", request.RequestId);
                        }
                    }
                    await SendResponseAsync(request, StoppedNote, false, stopped: true);
                    await TurnEndedAsync(request);
                    await SendStatusAsync(request, DragonStatusUpdate.STATUS_COMPLETE, "Stopped");
                    Interlocked.Increment(ref _totalRequestsCancelled);
                }
                else if (success)
                {
                    if (request.OnResponse != null)
                    {
                        try
                        {
                            await request.OnResponse(response!, isStreamed);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error in OnResponse for request: {RequestId}", request.RequestId);
                        }
                    }
                    await SendResponseAsync(request, response!, isStreamed);
                    await TurnEndedAsync(request);
                    await SendStatusAsync(request, DragonStatusUpdate.STATUS_COMPLETE, "Response complete");
                    Interlocked.Increment(ref _totalRequestsProcessed);
                }
                else
                {
                    await SendErrorAsync(request, errorType ?? "unknown", errorMessage ?? "Unknown error");
                    await TurnEndedAsync(request);
                    await SendStatusAsync(request, DragonStatusUpdate.STATUS_ERROR, $"Error: {errorMessage}");
                    Interlocked.Increment(ref _totalRequestsErrored);
                }

                request.IsProcessed = true;
            }
        }

        private static string Describe(TimeSpan budget) =>
            budget.TotalMinutes >= 1 ? $"{budget.TotalMinutes:0.#} min" : $"{budget.TotalSeconds:0} s";

        /// <summary>
        /// Sends a status update to the client
        /// </summary>
        private async Task SendStatusAsync(DragonRequest request, string statusType, string message)
        {
            if (_stopping) return;
            try
            {
                if (request.WebSocket.State != WebSocketState.Open)
                    return;

                var status = new DragonStatusUpdate
                {
                    RequestId = request.RequestId,
                    SessionId = request.SessionId,
                    StatusType = statusType,
                    Message = message
                };

                var json = JsonSerializer.Serialize(new
                {
                    type = "dragon_status",
                    requestId = request.RequestId,
                    sessionId = request.SessionId,
                    statusType,
                    message,
                    timestamp = DateTime.UtcNow
                }, s_writeOptions);
                await request.WebSocket.TrySendTextAsync(Encoding.UTF8.GetBytes(json), _logger);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to send status update for request: {RequestId}", request.RequestId);
            }
        }

        /// <summary>
        /// Runs the request's <see cref="DragonRequest.OnTurnEnded"/>, whatever became of its reply (TASK-374).
        /// </summary>
        private async Task TurnEndedAsync(DragonRequest request)
        {
            if (request.OnTurnEnded == null) return;
            try
            {
                await request.OnTurnEnded();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OnTurnEnded for request: {RequestId}", request.RequestId);
            }
        }

        /// <summary>
        /// Sends a response to the client
        /// </summary>
        private async Task SendResponseAsync(DragonRequest request, string response, bool isStreamed, bool stopped = false)
        {
            if (_stopping) return;
            try
            {
                if (request.WebSocket.State != WebSocketState.Open)
                    return;

                var json = JsonSerializer.Serialize(new
                {
                    type = "dragon_message",
                    requestId = request.RequestId,
                    sessionId = request.SessionId,
                    message = response,
                    isStreamed,
                    stopped = stopped ? true : (bool?)null,
                    receipt = DragonReceiptPayload.Receipt(request.Receipt),
                    sources = DragonReceiptPayload.Sources(request.Receipt),
                    timestamp = DateTime.UtcNow
                }, s_writeOptions);
                if (!await request.WebSocket.TrySendTextAsync(Encoding.UTF8.GetBytes(json), _logger))
                {
                    _logger.LogWarning("Dragon response for request {RequestId} was not delivered: the connection is gone", request.RequestId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send response for request: {RequestId}", request.RequestId);
            }
        }

        /// <summary>
        /// Sends an error to the client
        /// </summary>
        private async Task SendErrorAsync(DragonRequest request, string errorType, string errorMessage)
        {
            if (_stopping) return;
            try
            {
                if (request.WebSocket.State != WebSocketState.Open)
                    return;

                var json = JsonSerializer.Serialize(new
                {
                    type = "error",
                    requestId = request.RequestId,
                    sessionId = request.SessionId,
                    errorType,
                    message = errorMessage,
                    // What the turn's tools changed before it ended (TASK-250: a timed-out turn reported nothing)
                    receipt = DragonReceiptPayload.Receipt(request.Receipt),
                    timestamp = DateTime.UtcNow
                }, s_writeOptions);
                await request.WebSocket.TrySendTextAsync(Encoding.UTF8.GetBytes(json), _logger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send error for request: {RequestId}", request.RequestId);
            }
        }

        /// <summary>
        /// Logs statistics if enough time has passed
        /// </summary>
        private async Task LogStatisticsIfNeededAsync()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastStatisticsReport).TotalMinutes >= 5)
            {
                _lastStatisticsReport = now;
                var stats = GetStatistics();
                _logger.LogInformation("DragonRequestQueue Statistics: " +
                    "Active={Active}, Processed={Processed}, Cancelled={Cancelled}, Errored={Errored}",
                    stats.ActiveRequests, stats.TotalProcessed, stats.TotalCancelled, stats.TotalErrored);
            }
        }

        /// <summary>
        /// Stops the workers without throwing (TASK-181). Waiting requests are cancelled; a running answer cannot be
        /// stopped, so it is left to finish and sends nothing on its socket.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _stopping = true;

            // Cancel every request still waiting or running
            foreach (var request in _pending.Values)
            {
                try { request.CancellationTokenSource.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            _shutdownCts.Cancel();
            // The workers end quietly; a worker still inside a request's finally may yet release the limiter, so it is
            // disposed only once they all have ended
            if (_processingTask.Wait(TimeSpan.FromSeconds(5)))
                _concurrencyLimiter.Dispose();
            _shutdownCts.Dispose();
        }
    }

    /// <summary>
    /// Statistics for the request queue
    /// </summary>
    public class QueueStatistics
    {
        public int ActiveRequests { get; init; }
        public long TotalProcessed { get; init; }
        public long TotalCancelled { get; init; }
        public long TotalErrored { get; init; }
        public int MaxConcurrency { get; init; }
        public int AvailableSlots { get; init; }
    }

    /// <summary>
    /// Tracks detailed latency breakdown for Dragon requests
    /// </summary>
    internal class LatencyTracker
    {
        private readonly Dictionary<string, TimeSpan> _operationTimes = new();
        private readonly Dictionary<string, List<TimeSpan>> _delegationTimes = new();
        private readonly List<string> _delegationOrder = new();

        public void TrackOperation(string operationName, TimeSpan duration)
        {
            _operationTimes[operationName] = duration;
        }

        public void TrackDelegation(string agentName, TimeSpan duration)
        {
            if (!_delegationTimes.ContainsKey(agentName))
            {
                _delegationTimes[agentName] = new List<TimeSpan>();
                _delegationOrder.Add(agentName);
            }
            _delegationTimes[agentName].Add(duration);
        }

        public string GetDelegationSummary()
        {
            if (_delegationTimes.Count == 0)
                return "none";

            var parts = new List<string>();
            foreach (var agent in _delegationOrder)
            {
                var times = _delegationTimes[agent];
                var total = TimeSpan.FromMilliseconds(times.Sum(t => t.TotalMilliseconds));
                parts.Add($"{agent}={total.TotalMilliseconds:F0}ms");
            }
            return string.Join(", ", parts);
        }

        public string GetDetailedBreakdown()
        {
            var parts = new List<string>();

            // Add operation times
            foreach (var (op, time) in _operationTimes)
            {
                parts.Add($"{op}={time.TotalMilliseconds:F0}ms");
            }

            // Add delegation times
            foreach (var (agent, times) in _delegationTimes)
            {
                var total = TimeSpan.FromMilliseconds(times.Sum(t => t.TotalMilliseconds));
                var avg = TimeSpan.FromMilliseconds(times.Average(t => t.TotalMilliseconds));
                parts.Add($"{agent} total={total.TotalMilliseconds:F0}ms (avg={avg.TotalMilliseconds:F0}ms, calls={times.Count})");
            }

            return string.Join(", ", parts);
        }
    }
}
