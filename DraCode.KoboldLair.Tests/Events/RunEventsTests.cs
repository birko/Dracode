using Birko.AI.Orchestration.Models;
using System.Threading.Channels;
using DraCode.KoboldLair.Events.Run;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Events;

/// <summary>
/// The run event stream (TASK-037), on Birko's keyed broadcaster since TASK-131: events reach the subscribers of their
/// own <see cref="KoboldRunEvent.RunId"/>, each read with its per-run <see cref="KoboldRunEvent.Sequence"/>, a slow
/// reader never blocks the run, completion ends the readers, and a run nobody watches is offered to
/// <see cref="RunEvents.RunStartedUnwatched"/> at its start (TASK-184), whose subscription then receives that start.
/// </summary>
public class RunEventsTests
{
    private static readonly Guid Run = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static async Task<List<KoboldRunEvent>> Drain(ChannelReader<KoboldRunEvent> r, int count)
    {
        var list = new List<KoboldRunEvent>();
        for (int i = 0; i < count; i++) list.Add(await r.ReadAsync());
        return list;
    }

    [Fact]
    public void Publish_with_no_subscriber_is_a_noop_and_never_throws()
    {
        var events = new RunEvents();
        var act = () => events.Publish(new RunErrorEvent { RunId = Run, Message = "x" });
        act.Should().NotThrow();
    }

    [Fact]
    public async Task Subscriber_receives_its_runs_events_in_order_with_monotonic_sequence()
    {
        var events = new RunEvents();
        using var sub = events.Subscribe(Run, out var reader);

        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "write_file" });
        events.Publish(new ToolCallStartedEvent { RunId = Other, ToolName = "elsewhere" });
        events.Publish(new ToolCallResultEvent { RunId = Run, ToolName = "write_file" });

        var got = await Drain(reader, 2);
        got.Select(e => e.Kind).Should().Equal("tool_call_started", "tool_call_result");
        got.Select(e => e.Sequence).Should().Equal(1, 2);
        reader.TryPeek(out _).Should().BeFalse("another run's event never reaches this run's subscriber");
    }

    [Fact]
    public async Task Subscriber_attached_mid_run_only_sees_subsequent_events()
    {
        var events = new RunEvents();
        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "before" });

        using var sub = events.Subscribe(Run, out var reader);
        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "after" });

        var got = await Drain(reader, 1);
        got.Should().ContainSingle().Which.Should().BeOfType<ToolCallStartedEvent>()
            .Which.ToolName.Should().Be("after");
    }

    [Fact]
    public async Task Slow_subscriber_drops_oldest_instead_of_blocking_and_the_gap_shows_in_the_sequence()
    {
        var events = new RunEvents(capacity: 2);
        using var sub = events.Subscribe(Run, out var reader);

        for (int i = 0; i < 5; i++)
            events.Publish(new ToolCallResultEvent { RunId = Run, ToolName = $"t{i}", ResultPreview = i.ToString() });

        var got = await Drain(reader, 2);
        got.Select(e => ((ToolCallResultEvent)e).ResultPreview).Should().Equal("3", "4");
        got.Select(e => e.Sequence).Should().Equal(4, 5);
    }

    [Fact]
    public async Task CompleteRun_completes_the_reader()
    {
        var events = new RunEvents();
        using var sub = events.Subscribe(Run, out var reader);

        events.CompleteRun(Run);

        (await reader.WaitToReadAsync()).Should().BeFalse("the reader is completed once the run ends");
        reader.Completion.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Disposing_the_last_subscription_detaches_it()
    {
        var events = new RunEvents();
        var sub = events.Subscribe(Run, out _);
        events.SubscriberCount(Run).Should().Be(1);

        sub.Dispose();

        events.SubscriberCount(Run).Should().Be(0);
    }

    [Fact]
    public async Task An_unwatched_run_start_is_offered_to_the_hook_and_its_subscription_receives_that_start()
    {
        var events = new RunEvents();
        ChannelReader<KoboldRunEvent>? adopted = null;
        var offered = new List<Guid>();
        events.RunStartedUnwatched = started =>
        {
            offered.Add(started.RunId);
            events.Subscribe(started.RunId, out var reader);
            adopted = reader;
        };

        events.Publish(new RunStartedEvent { RunId = Run, ProjectId = "p-1" });
        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "write_file" });

        offered.Should().Equal(Run);
        var got = await Drain(adopted!, 2);
        got.Select(e => e.Kind).Should().Equal("run_started", "tool_call_started");
        got.Select(e => e.Sequence).Should().Equal(1, 2);
    }

    [Fact]
    public void The_hook_is_offered_only_run_starts_and_only_runs_nobody_watches()
    {
        var events = new RunEvents();
        var offered = 0;
        events.RunStartedUnwatched = _ => offered++;

        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "no start" });
        offered.Should().Be(0, "only a run's start is offered");

        using var sub = events.Subscribe(Other, out _);
        events.Publish(new RunStartedEvent { RunId = Other });
        offered.Should().Be(0, "a watched run is not offered");

        events.Publish(new RunStartedEvent { RunId = Run });
        offered.Should().Be(1);
    }

    [Fact]
    public void A_throwing_hook_never_breaks_the_run()
    {
        var events = new RunEvents();
        events.RunStartedUnwatched = _ => throw new InvalidOperationException("watcher failed");

        var act = () => events.Publish(new RunStartedEvent { RunId = Run });

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Scripted_run_emits_expected_event_sequence()
    {
        var events = new RunEvents();
        using var sub = events.Subscribe(Run, out var reader);

        events.Publish(new ToolCallStartedEvent { RunId = Run, ToolName = "write_file" });
        events.Publish(new ToolCallResultEvent { RunId = Run, ToolName = "write_file" });
        events.Publish(new ReflectionEvent { RunId = Run, Entry = new ReflectionEntry { ConfidencePercent = 70 } });
        events.Publish(new PlanStepUpdatedEvent { RunId = Run, StepIndex = 1, Status = StepStatus.Completed, CompletedSteps = 1, TotalSteps = 3 });
        events.Publish(new RunCompletedEvent { RunId = Run, FinalStatus = KoboldStatus.Done, CompletedSteps = 3, TotalSteps = 3 });

        var got = await Drain(reader, 5);
        got.Select(e => e.Kind).Should().Equal(
            "tool_call_started", "tool_call_result", "reflection", "plan_step_updated", "run_completed");
        got.Select(e => e.Sequence).Should().Equal(1, 2, 3, 4, 5);
    }
}
