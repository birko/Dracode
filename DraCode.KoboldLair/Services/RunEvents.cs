using System.Threading.Channels;
using Birko.EventBus.Live;
using DraCode.KoboldLair.Events.Run;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The Kobold run event stream (TASK-037): the <c>/kobold</c> WebSocket, the SSE stream and the
    /// <see cref="RunRegistry"/> subscribe to a run by its <c>runId</c>, and the run publishes to it. The fan-out is
    /// Birko's <see cref="KeyedEventBroadcaster{TKey, TEvent}"/> (TASK-131): publishing never blocks or throws, a slow
    /// subscriber loses its oldest events (seen as a gap in <see cref="KoboldRunEvent.Sequence"/>), a subscriber may
    /// attach before the run starts, and nothing is replayed. What is DraCode's: events are keyed by their own
    /// <see cref="KoboldRunEvent.RunId"/>, each is read with its per-run sequence set, and a run nobody watches is
    /// offered at its start to <see cref="RunStartedUnwatched"/>.
    /// </summary>
    public sealed class RunEvents
    {
        private readonly KeyedEventBroadcaster<Guid, KoboldRunEvent> _broadcaster;

        public RunEvents(int capacity = KeyedEventBroadcaster<Guid, KoboldRunEvent>.DefaultCapacity)
        {
            _broadcaster = new KeyedEventBroadcaster<Guid, KoboldRunEvent>(capacity, keyOf: e => e.RunId);
            _broadcaster.Unwatched = (_, evt) =>
            {
                if (evt is RunStartedEvent started) RunStartedUnwatched?.Invoke(started);
            };
        }

        /// <summary>
        /// Called, synchronously and before delivery, when a run starts that nobody has subscribed to: a Kobold the
        /// pipeline started rather than a transport (TASK-184). A handler that subscribes to the run receives this
        /// <see cref="RunStartedEvent"/> and everything after it. Exceptions are swallowed. Two racing first publishes
        /// of one run may both call it, so a handler must be idempotent.
        /// </summary>
        public Action<RunStartedEvent>? RunStartedUnwatched { get; set; }

        /// <summary>Delivers the event to its run's current subscribers. Never blocks, never throws.</summary>
        public void Publish(KoboldRunEvent evt) => _broadcaster.Publish(evt);

        /// <summary>
        /// Attaches a subscriber to <paramref name="runId"/>, which reads the events published from now on, each with
        /// its <see cref="KoboldRunEvent.Sequence"/>. Dispose the result to detach.
        /// </summary>
        public IDisposable Subscribe(Guid runId, out ChannelReader<KoboldRunEvent> reader)
        {
            var subscription = _broadcaster.Subscribe(runId);
            reader = new SequencedReader(subscription.Reader);
            return subscription;
        }

        /// <summary>How many subscribers the run currently has (0 for an unknown run).</summary>
        public int SubscriberCount(Guid runId) => _broadcaster.SubscriberCount(runId);

        /// <summary>Completes every subscriber's reader for the run. Called when the run ends, however it ends.</summary>
        public void CompleteRun(Guid runId) => _broadcaster.Complete(runId);

        /// <summary>Reads the broadcaster's buffer, setting each event's sequence on the event.</summary>
        private sealed class SequencedReader(ChannelReader<LiveEvent<KoboldRunEvent>> inner) : ChannelReader<KoboldRunEvent>
        {
            public override Task Completion => inner.Completion;
            public override bool CanCount => inner.CanCount;
            public override int Count => inner.Count;
            public override bool CanPeek => inner.CanPeek;

            public override bool TryRead(out KoboldRunEvent item)
            {
                var read = inner.TryRead(out var live);
                item = read ? Stamped(live) : null!;
                return read;
            }

            public override bool TryPeek(out KoboldRunEvent item)
            {
                var peeked = inner.TryPeek(out var live);
                item = peeked ? Stamped(live) : null!;
                return peeked;
            }

            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
                inner.WaitToReadAsync(cancellationToken);

            private static KoboldRunEvent Stamped(LiveEvent<KoboldRunEvent> live) => live.Event with { Sequence = (int)live.Sequence };
        }
    }
}
