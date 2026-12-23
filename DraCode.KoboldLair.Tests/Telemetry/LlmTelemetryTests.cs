using System.Collections.Concurrent;
using System.Diagnostics;
using Birko.AI.Models;
using Birko.AI.Resilience.Services;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DraCode.KoboldLair.Tests.Telemetry;

/// <summary>
/// An LLM call is traced (TASK-124, Birko TASK-1063): a provider built the way KoboldLair builds it, wrapped for cost
/// tracking, makes one "Birko.AI" chat span per call, with its provider, model and tokens, and an Error span when the
/// call fails. ServiceDefaults exports that source to the Aspire dashboard.
/// </summary>
public class LlmTelemetryTests : IAsyncLifetime
{
    private WebApplication _ollama = null!;
    private string _url = null!;
    private volatile bool _fail;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _ollama = builder.Build();
        _ollama.MapPost("/api/chat", () => _fail
            ? Results.StatusCode(StatusCodes.Status401Unauthorized)
            : Results.Json(new
            {
                model = "tiny",
                message = new { role = "assistant", content = "hi" },
                done = true,
                done_reason = "stop",
                prompt_eval_count = 7,
                eval_count = 3,
            }));
        await _ollama.StartAsync();
        _url = _ollama.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync() => await _ollama.DisposeAsync();

    private async Task<List<Activity>> CallAsync()
    {
        // A listener hears the whole process, other tests' calls included: only this call's trace counts
        using var trace = new Activity("test").Start();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Birko.AI",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        var provider = KoboldLairAgentFactory.CreateLlmProvider("ollama",
            new Dictionary<string, string> { ["model"] = "tiny", ["baseUrl"] = _url },
            costTracker: new CostTrackingService(new Birko.AI.Resilience.Configuration.CostTrackingConfiguration(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CostTrackingService>.Instance));
        provider.Should().BeOfType<TrackedLlmProvider>("KoboldLair's providers are wrapped for cost tracking");
        try
        {
            await provider.SendMessageAsync(new List<Message> { new() { Role = "user", Content = "hello" } }, new List<Tool>(), "be brief");
        }
        catch
        {
        }
        return spans.Where(s => s.TraceId == trace.TraceId).ToList();
    }

    [Fact]
    public async Task A_call_is_one_chat_span_with_its_provider_model_and_tokens()
    {
        var spans = await CallAsync();

        var span = spans.Should().ContainSingle().Subject;
        span.Kind.Should().Be(ActivityKind.Client);
        span.GetTagItem("gen_ai.operation.name").Should().Be("chat");
        span.GetTagItem("gen_ai.provider.name").Should().Be("Ollama");
        span.GetTagItem("gen_ai.request.model").Should().Be("tiny");
        span.GetTagItem("gen_ai.usage.input_tokens")?.ToString().Should().Be("7");
        span.GetTagItem("gen_ai.usage.output_tokens")?.ToString().Should().Be("3");
        span.Status.Should().NotBe(ActivityStatusCode.Error);
        span.TagObjects.Select(t => t.Value?.ToString()).Should().NotContain(v => v != null && (v.Contains("hello") || v.Contains("be brief")),
            "no prompt text is recorded");
    }

    [Fact]
    public async Task A_failed_call_is_an_error_span()
    {
        _fail = true;

        var spans = await CallAsync();

        var span = spans.Should().ContainSingle().Subject;
        span.Status.Should().Be(ActivityStatusCode.Error);
        span.GetTagItem("error.type").Should().NotBeNull();
    }
}
