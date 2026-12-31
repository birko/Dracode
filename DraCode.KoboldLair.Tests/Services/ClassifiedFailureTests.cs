using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Retry or fail from the provider's classification (TASK-129, Birko TASK-531): a failed model call carries an
/// <see cref="LlmFailure"/> from the Kobold's run to the task, whose category it decides and whose Retry-After the next
/// retry waits out; only failures that are text alone (tool output, exceptions) go through ErrorClassifier, which no
/// longer reads HTTP codes, rate limits or quotas out of words.
/// </summary>
public class ClassifiedFailureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-classified-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static TaskRecord Failed(TaskTracker tracker, string message, LlmFailure? failure = null)
    {
        var task = tracker.AddTask("[api-1] build the API");
        tracker.SetError(task, message, failure);
        return task;
    }

    [Fact]
    public void A_provider_failure_decides_the_category_whatever_its_text_says()
    {
        var tracker = new TaskTracker();

        Failed(tracker, "LLM error: 429 quota exceeded", new LlmFailure(LlmFailureKind.Billing, 429)).ErrorCategory
            .Should().Be("Permanent", "out of credit is not fixed by waiting");
        Failed(tracker, "LLM error: invalid api key", new LlmFailure(LlmFailureKind.Unauthorized, 401)).ErrorCategory
            .Should().Be("Permanent");
        Failed(tracker, "LLM error: syntax error in request", new LlmFailure(LlmFailureKind.ServerError, 500)).ErrorCategory
            .Should().Be("Transient", "the classification wins over the words");
    }

    [Fact]
    public void Text_alone_no_longer_reads_codes_and_quotas_out_of_words()
    {
        var tracker = new TaskTracker();

        Failed(tracker, "Build failed at line 500 of parser.cs: syntax error").ErrorCategory
            .Should().Be("Permanent", "a '500' in a line number is not a server error");
        Failed(tracker, "npm install: connection refused").ErrorCategory.Should().Be("Transient");
        Failed(tracker, "test run timed out").ErrorCategory.Should().Be("Transient");
        ErrorClassifier.Classify("you have exceeded your quota, please check your plan and billing")
            .Should().NotBe(ErrorClassifier.ErrorCategory.Permanent).And.Be(ErrorClassifier.Classify("an unrecognised failure"),
                "quota words are no longer special: a provider's quota comes classified");
    }

    [Fact]
    public void The_next_retry_waits_out_retry_after_or_the_backoff_whichever_is_later()
    {
        var tracker = new TaskTracker();
        var before = DateTime.UtcNow;

        var asked = Failed(tracker, "rate limited", new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromMinutes(5)));
        asked.NextRetryAt.Should().BeOnOrAfter(before.AddMinutes(5));

        var shortWait = Failed(tracker, "rate limited", new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromSeconds(5)));
        shortWait.NextRetryAt.Should().BeOnOrAfter(before.AddMinutes(1), "never sooner than the first backoff");

        // A later failure (retries already counted): its longer backoff, unless Retry-After is later still (TASK-352)
        var retried = tracker.AddTask("[api-2] build more");
        retried.RetryCount = 2;
        tracker.SetError(retried, "rate limited", new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromSeconds(5)));
        retried.NextRetryAt.Should().BeOnOrAfter(before.AddMinutes(5)).And.BeBefore(before.AddMinutes(6));
        tracker.SetError(retried, "rate limited", new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromMinutes(20)));
        retried.NextRetryAt.Should().BeOnOrAfter(before.AddMinutes(20));
        tracker.SetError(retried, "rate limited", new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromSeconds(1)));
        retried.NextRetryAt.Should().BeOnOrAfter(before.AddMinutes(20), "a shorter Retry-After never brings a retry forward");
    }

    [Fact]
    public void Recovery_reads_the_stored_category_and_falls_back_to_the_text_for_older_tasks()
    {
        var permanentWithTransientWords = new TaskRecord { ErrorMessage = "503 service unavailable", ErrorCategory = "Permanent" };
        var transientWithPermanentWords = new TaskRecord { ErrorMessage = "syntax error", ErrorCategory = "Transient" };
        var older = new TaskRecord { ErrorMessage = "syntax error", ErrorCategory = null };

        FailureRecoveryJob.GaveUpReason(permanentWithTransientWords, 5).Should().NotBeNull();
        FailureRecoveryJob.GaveUpReason(transientWithPermanentWords, 5).Should().BeNull();
        FailureRecoveryJob.GaveUpReason(older, 5).Should().NotBeNull("a task stored before TASK-129 is read from its text");
    }

    [Fact]
    public async Task A_crash_replay_keeps_the_classification()
    {
        Directory.CreateDirectory(_dir);
        var wal = new TaskStateWal(Path.Combine(_dir, "api-tasks.md"));
        var failure = new LlmFailure(LlmFailureKind.RateLimited, 429, TimeSpan.FromMinutes(3));

        await wal.AppendAsync(new WalEntry(DateTime.UtcNow, "t-1", "Working", "Failed", "coding", "rate limited", failure));
        var replayed = (await wal.ReadAllAsync()).Should().ContainSingle().Subject;
        wal.Dispose();

        replayed.Failure.Should().Be(failure);
    }

    [Fact]
    public async Task A_Kobold_whose_model_call_fails_keeps_the_classified_failure()
    {
        var failure = new LlmFailure(LlmFailureKind.Billing, 402);
        var provider = new FailingProvider(LlmResponse.Error("Payment required", failure));
        var agent = new CodingAgent(provider, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        Directory.CreateDirectory(_dir);
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "build the API", "proj-classified");

        await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 3);

        kobold.HasError.Should().BeTrue();
        kobold.Failure.Should().Be(failure);
    }

    private sealed class FailingProvider(LlmResponse response) : ILlmProvider
    {
        public string Name => "failing";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => Task.FromResult(response);

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
