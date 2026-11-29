using System.Text.Json;
using Birko.Data.EventSourcing.Events;
using DraCode.KoboldLair.Events.Specification;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;
using SpecModel = DraCode.KoboldLair.Models.Projects.Specification;

namespace DraCode.KoboldLair.Services.EventSourcing
{
    /// <summary>
    /// High-level service for recording and querying specification domain events.
    /// Wraps IAsyncEventStore with specification-specific operations.
    /// </summary>
    public class SpecificationEventService
    {
        private readonly IAsyncEventStore _eventStore;
        private readonly ILogger<SpecificationEventService>? _logger;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private readonly Func<string, Task<IReadOnlyList<IEvent>>>? _scan;

        /// <param name="scan">Every event of a type, across all specifications (TASK-226,
        /// <c>DataStores.SpecificationEventScan</c>); used once per specification to gather its older history. Null: none
        /// is gathered.</param>
        public SpecificationEventService(IAsyncEventStore eventStore, ILogger<SpecificationEventService>? logger = null,
            Func<string, Task<IReadOnlyList<IEvent>>>? scan = null)
        {
            _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
            _logger = logger;
            _scan = scan;
        }

        /// <summary>
        /// Called with a specification once its stable id is assigned (TASK-226), to mirror it to its project
        /// (<c>Project.Tracking.SpecificationId</c>). The sidecar holds the id; this is a copy.
        /// </summary>
        public Func<SpecModel, Task>? IdAssigned { get; set; }

        /// <summary>Every event of <paramref name="eventType"/> in the store (TASK-226); empty without a scan.</summary>
        public async Task<IReadOnlyList<IEvent>> FindEventsAsync(string eventType) =>
            _scan != null ? await _scan(eventType) : Array.Empty<IEvent>();

        /// <summary>
        /// Gathers a specification's history recorded before its id was saved (TASK-226): before then every load had an id
        /// of its own, so its events lie in many streams. Found: each stream that created a specification of this name
        /// (and project, when both say), and each stream chained to those, or to the current content and features, by an
        /// update's content hashes or a feature event's feature id (an empty specification's hash links nothing). Their
        /// events are copied, oldest first, under a new id,
        /// which is returned; the old streams are left as they are.
        /// </summary>
        public async Task<Guid> GatherHistoryAsync(SpecModel spec)
        {
            var id = Guid.NewGuid();
            if (_scan == null)
                return id;
            try
            {
                var empty = SpecModel.ComputeHash("");
                var known = new HashSet<string>();
                void Know(string? hash) { if (!string.IsNullOrEmpty(hash) && hash != empty) known.Add(hash); }
                Know(spec.ContentHash);
                if (!string.IsNullOrEmpty(spec.Content)) Know(SpecModel.ComputeHash(spec.Content));

                var streams = new HashSet<Guid>();
                foreach (var e in await _scan(SpecificationEventTypes.Created))
                {
                    var data = Parse<SpecificationCreatedData>(e.EventData);
                    if (data == null || !string.Equals(data.Name, spec.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrEmpty(data.ProjectId) && !string.IsNullOrEmpty(spec.ProjectId) && data.ProjectId != spec.ProjectId)
                        continue;
                    streams.Add(e.AggregateGuid);
                    Know(data.ContentHash);
                }

                // What links a stream to the specification: an update's content hashes, a feature event's feature id (features
                // keep their ids in the sidecar, so a stream that touched one of this specification's features is its own)
                foreach (var feature in spec.Features)
                    if (!string.IsNullOrEmpty(feature.Id)) known.Add("feature:" + feature.Id);
                var links = new List<(Guid Stream, string[] Keys)>();
                foreach (var e in await _scan(SpecificationEventTypes.Updated))
                    if (Parse<SpecificationUpdatedData>(e.EventData) is { } u)
                        links.Add((e.AggregateGuid, new[] { u.PreviousContentHash, u.NewContentHash }
                            .Where(h => !string.IsNullOrEmpty(h) && h != empty).ToArray()));
                foreach (var type in new[] { SpecificationEventTypes.FeatureAdded, SpecificationEventTypes.FeatureModified, SpecificationEventTypes.FeatureRemoved })
                    foreach (var e in await _scan(type))
                        if (Parse<FeatureReference>(e.EventData) is { FeatureId.Length: > 0 } f)
                            links.Add((e.AggregateGuid, new[] { "feature:" + f.FeatureId }));

                for (var grew = true; grew;)
                {
                    grew = false;
                    foreach (var (stream, keys) in links)
                        if (streams.Contains(stream))
                        {
                            foreach (var key in keys)
                                grew |= known.Add(key);
                        }
                        else if (keys.Any(known.Contains))
                        {
                            streams.Add(stream);
                            grew = true;
                        }
                }
                if (streams.Count == 0)
                    return id;

                var events = new List<IEvent>();
                foreach (var stream in streams)
                    events.AddRange(await _eventStore.ReadAsync(stream));
                var version = 0L;
                var copies = events.OrderBy(e => e.OccurredAt).ThenBy(e => e.Version)
                    .Select(e => new DomainEvent(id, ++version, e.EventType, e.EventData) { OccurredAt = e.OccurredAt, Metadata = e.Metadata })
                    .ToList();
                await _eventStore.AppendRangeAsync(copies);
                _logger?.LogInformation("Gathered {Count} earlier event(s) of specification {Name} from {Streams} stream(s) under {Id}",
                    copies.Count, spec.Name, streams.Count, id);
            }
            catch (Exception ex)
            {
                // Its earlier history is not found; the specification keeps a history from now on
                _logger?.LogWarning(ex, "Could not gather the earlier history of specification {Name}", spec.Name);
            }
            return id;
        }

        /// <summary>The feature a feature event is about.</summary>
        private sealed class FeatureReference
        {
            public string FeatureId { get; set; } = "";
        }

        private static T? Parse<T>(string json) where T : class
        {
            try { return JsonSerializer.Deserialize<T>(json, JsonOptions); }
            catch { return null; }
        }

        /// <summary>
        /// Records a specification creation event.
        /// </summary>
        public async Task RecordSpecificationCreatedAsync(string specId, string name, string content, string projectId)
        {
            var aggregateId = ToGuid(specId);
            var data = new SpecificationCreatedData
            {
                Name = name,
                Content = content,
                ProjectId = projectId,
                ContentHash = Models.Projects.Specification.ComputeHash(content)
            };

            var version = await AppendNextAsync(aggregateId, SpecificationEventTypes.Created, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded SpecificationCreated event for {SpecId} v{Version}", specId, version);
        }

        /// <summary>
        /// Records a specification content update event.
        /// </summary>
        public async Task RecordSpecificationUpdatedAsync(string specId, string content, string previousHash, int version, string? changeDescription = null)
        {
            var aggregateId = ToGuid(specId);
            var data = new SpecificationUpdatedData
            {
                Content = content,
                PreviousContentHash = previousHash,
                NewContentHash = Models.Projects.Specification.ComputeHash(content),
                Version = version,
                ChangeDescription = changeDescription
            };

            var eventVersion = await AppendNextAsync(aggregateId, SpecificationEventTypes.Updated, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded SpecificationUpdated event for {SpecId} v{Version}", specId, eventVersion);
        }

        /// <summary>
        /// Records a specification approval event.
        /// </summary>
        public async Task RecordSpecificationApprovedAsync(string specId, string approvedBy = "Dragon")
        {
            var aggregateId = ToGuid(specId);
            var data = new SpecificationApprovedData { ApprovedBy = approvedBy };

            var version = await AppendNextAsync(aggregateId, SpecificationEventTypes.Approved, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded SpecificationApproved event for {SpecId}", specId);
        }

        /// <summary>
        /// Records a feature addition event.
        /// </summary>
        public async Task RecordFeatureAddedAsync(string specId, Feature feature)
        {
            var aggregateId = ToGuid(specId);
            var data = new FeatureAddedData
            {
                FeatureId = feature.Id,
                Name = feature.Name,
                Description = feature.Description,
                Priority = feature.Priority
            };

            var version = await AppendNextAsync(aggregateId, SpecificationEventTypes.FeatureAdded, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded FeatureAdded event for {FeatureName} in {SpecId}", feature.Name, specId);
        }

        /// <summary>
        /// Records a feature modification event.
        /// </summary>
        public async Task RecordFeatureModifiedAsync(string specId, string featureId, string name,
            string? description, string? priority, string? previousDescription, string? previousPriority)
        {
            var aggregateId = ToGuid(specId);
            var data = new FeatureModifiedData
            {
                FeatureId = featureId,
                Name = name,
                Description = description,
                Priority = priority,
                PreviousDescription = previousDescription,
                PreviousPriority = previousPriority
            };

            var version = await AppendNextAsync(aggregateId, SpecificationEventTypes.FeatureModified, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded FeatureModified event for {FeatureId} in {SpecId}", featureId, specId);
        }

        /// <summary>
        /// Records a feature removal event.
        /// </summary>
        public async Task RecordFeatureRemovedAsync(string specId, string featureId, string name, string? reason = null)
        {
            var aggregateId = ToGuid(specId);
            var data = new FeatureRemovedData
            {
                FeatureId = featureId,
                Name = name,
                Reason = reason
            };

            var version = await AppendNextAsync(aggregateId, SpecificationEventTypes.FeatureRemoved, JsonSerializer.Serialize(data, JsonOptions));
            _logger?.LogDebug("Recorded FeatureRemoved event for {FeatureId} in {SpecId}", featureId, specId);
        }

        /// <summary>
        /// Returns the full event history for a specification, ordered by version.
        /// </summary>
        public async Task<IEnumerable<SpecificationEventRecord>> GetSpecificationHistoryAsync(string specId)
        {
            var aggregateId = ToGuid(specId);
            var events = await _eventStore.ReadAsync(aggregateId);

            return events.Select(e => new SpecificationEventRecord
            {
                EventId = e.EventGuid,
                Version = e.Version,
                EventType = e.EventType,
                OccurredAt = e.OccurredAt,
                EventData = e.EventData
            });
        }

        /// <summary>
        /// Returns events up to a specific version (for point-in-time replay).
        /// </summary>
        public async Task<IEnumerable<SpecificationEventRecord>> GetHistoryUpToVersionAsync(string specId, long maxVersion)
        {
            var aggregateId = ToGuid(specId);
            var events = await _eventStore.ReadUpToVersionAsync(aggregateId, maxVersion);

            return events.Select(e => new SpecificationEventRecord
            {
                EventId = e.EventGuid,
                Version = e.Version,
                EventType = e.EventType,
                OccurredAt = e.OccurredAt,
                EventData = e.EventData
            });
        }

        /// <summary>
        /// Appends an event at the aggregate's next version. The store rejects a version another writer took between
        /// the read and the append (TASK-127: <see cref="EventStoreConcurrencyException"/>, from its unique index); the
        /// version is then read again and the append retried after a short random pause, so concurrent changes to one
        /// specification all land: each round one writer wins, so <see cref="MaxAppendAttempts"/> covers that many writers
        /// at once (TASK-228: on MongoDB ten writers exhausted five attempts).
        /// </summary>
        /// <summary>How many times one change is tried before its conflict is reported.</summary>
        public const int MaxAppendAttempts = 32;

        private async Task<long> AppendNextAsync(Guid aggregateId, string eventType, string eventData)
        {
            for (var attempt = 1; ; attempt++)
            {
                var version = await _eventStore.GetVersionAsync(aggregateId) + 1;
                try
                {
                    await _eventStore.AppendAsync(new DomainEvent(aggregateId, version, eventType, eventData));
                    return version;
                }
                catch (EventStoreConcurrencyException) when (attempt < MaxAppendAttempts)
                {
                    _logger?.LogDebug("Version {Version} of {AggregateId} was taken by another writer; retrying", version, aggregateId);
                    await Task.Delay(Random.Shared.Next(1, 10 * Math.Min(attempt, 5)));
                }
            }
        }

        /// <summary>
        /// Converts a string ID to a deterministic GUID.
        /// If the ID is already a valid GUID, parses it directly.
        /// Otherwise, creates a deterministic GUID from the string hash.
        /// </summary>
        private static Guid ToGuid(string id)
        {
            if (Guid.TryParse(id, out var guid))
                return guid;

            // Deterministic GUID from string hash
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(id));
            var guidBytes = new byte[16];
            Array.Copy(hash, guidBytes, 16);
            return new Guid(guidBytes);
        }
    }

    /// <summary>
    /// Simplified event record for display/query purposes.
    /// </summary>
    public class SpecificationEventRecord
    {
        public Guid EventId { get; set; }
        public long Version { get; set; }
        public string EventType { get; set; } = string.Empty;
        public DateTime OccurredAt { get; set; }
        public string EventData { get; set; } = "{}";
    }
}
