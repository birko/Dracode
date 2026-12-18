using Birko.AI.Models;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Write-Ahead Log entry for task state changes
    /// </summary>
    public record WalEntry(
        DateTime Timestamp,
        string TaskId,
        string PreviousStatus,
        string NewStatus,
        string? AssignedAgent = null,
        string? ErrorMessage = null,
        LlmFailure? Failure = null,
        // TASK-286: an error's category when the caller set it (a git failure is permanent), and the commit a Done
        // landed, so a replay after a crash between the commit and the next save keeps both
        string? ErrorCategory = null,
        string? CommitSha = null);

    /// <summary>
    /// Write-Ahead Log for task state changes to prevent data loss during crashes.
    /// Appends critical state transitions to a log file before updating in-memory state.
    /// </summary>
    public class TaskStateWal : IDisposable
    {
        private readonly string _walPath;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ILogger? _logger;
        private bool _disposed;

        public TaskStateWal(string taskFilePath, ILogger? logger = null)
        {
            _walPath = Path.ChangeExtension(taskFilePath, ".wal");
            _logger = logger;
        }

        /// <summary>
        /// Appends a state transition to the WAL
        /// </summary>
        public async Task AppendAsync(WalEntry entry)
        {
            if (_disposed) return;

            await _writeLock.WaitAsync();
            try
            {
                var json = JsonSerializer.Serialize(entry);
                await File.AppendAllLinesAsync(_walPath, new[] { json });
                _logger?.LogDebug("WAL: {TaskId} {PreviousStatus} → {NewStatus}", 
                    entry.TaskId, entry.PreviousStatus, entry.NewStatus);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to append to WAL: {Path}", _walPath);
                throw;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// Reads all entries from the WAL for recovery
        /// </summary>
        public async Task<List<WalEntry>> ReadAllAsync()
        {
            if (!File.Exists(_walPath))
                return new List<WalEntry>();

            try
            {
                var lines = await File.ReadAllLinesAsync(_walPath);
                var entries = new List<WalEntry>();

                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        var entry = JsonSerializer.Deserialize<WalEntry>(line);
                        if (entry != null)
                            entries.Add(entry);
                    }
                    catch (JsonException ex)
                    {
                        _logger?.LogWarning(ex, "Skipping malformed WAL entry: {Line}", line);
                    }
                }

                _logger?.LogInformation("Read {Count} entries from WAL: {Path}", entries.Count, _walPath);
                return entries;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to read WAL: {Path}", _walPath);
                return new List<WalEntry>();
            }
        }

        /// <summary>
        /// The log's length now (TASK-293): taken before a save snapshots the tasks, it marks the entries that save holds.
        /// </summary>
        public async Task<long> MarkAsync()
        {
            await _writeLock.WaitAsync();
            try
            {
                return File.Exists(_walPath) ? new FileInfo(_walPath).Length : 0;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// Clears the entries a successful task file save holds: those before <paramref name="mark"/>
        /// (<see cref="MarkAsync"/>, taken before the save's snapshot). An entry appended after it is kept, since the save
        /// may not hold its change (TASK-293: deleting the whole log dropped it). Without a mark the whole log goes.
        /// </summary>
        public async Task CheckpointAsync(long? mark = null)
        {
            if (!File.Exists(_walPath)) return;

            await _writeLock.WaitAsync();
            try
            {
                var length = new FileInfo(_walPath).Length;
                if (mark is not { } upTo || length <= upTo)
                {
                    File.Delete(_walPath);
                    _logger?.LogDebug("WAL checkpoint: cleared {Path}", _walPath);
                    return;
                }

                byte[] tail;
                using (var stream = new FileStream(_walPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    stream.Seek(upTo, SeekOrigin.Begin);
                    tail = new byte[length - upTo];
                    await stream.ReadExactlyAsync(tail);
                }
                await Birko.Helpers.AtomicFile.WriteAsync(_walPath, s => s.WriteAsync(tail).AsTask());
                _logger?.LogDebug("WAL checkpoint: kept {Bytes} bytes appended after the save's snapshot in {Path}",
                    tail.Length, _walPath);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to clear WAL after checkpoint: {Path}", _walPath);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <summary>
        /// Checks if WAL exists and has entries (indicates incomplete writes)
        /// </summary>
        public bool HasUncommittedChanges()
        {
            return File.Exists(_walPath) && new FileInfo(_walPath).Length > 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _writeLock?.Dispose();
        }
    }
}
