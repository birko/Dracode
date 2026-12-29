using System.Diagnostics;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace DraCode.KoboldLair.Tests.Telemetry;

/// <summary>
/// ServiceDefaults exports Birko's telemetry (TASK-124): every Birko ActivitySource and Meter ("Birko.*", the store
/// ones today and Birko.AI's) is listened to, so its spans and metrics reach the Aspire dashboard; other libraries'
/// sources stay out unless added.
/// </summary>
[Collection("process-wide activity listeners")] // one listens to every source, the other checks nobody does
public class ServiceDefaultsTelemetryTests
{
    [Theory]
    [InlineData("Birko.Data.Store")]
    [InlineData("Birko.AI")]
    public void A_Birko_activity_source_is_traced(string name)
    {
        using var host = Host();
        host.Services.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource(name);

        source.HasListeners().Should().BeTrue();
        using var activity = source.StartActivity("call");
        activity.Should().NotBeNull("a span is recorded for export");
        activity!.Recorded.Should().BeTrue();
    }

    [Fact]
    public void Another_librarys_source_is_not_traced()
    {
        using var host = Host();
        host.Services.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource("Some.Other.Library");

        source.HasListeners().Should().BeFalse();
    }

    [Theory]
    [InlineData("Birko.Data.Store")]
    [InlineData("Birko.AI")]
    public void A_Birko_meter_is_collected(string name)
    {
        // as Aspire runs it: an OTLP endpoint gives the metrics a reader (nothing listens on this port)
        using var host = Host(otlpEndpoint: "http://127.0.0.1:9");
        host.Services.GetRequiredService<MeterProvider>();
        using var meter = new Meter(name);

        meter.CreateCounter<long>("calls").Enabled.Should().BeTrue();
    }

    [Fact]
    public void Another_librarys_meter_is_not_collected()
    {
        using var host = Host(otlpEndpoint: "http://127.0.0.1:9");
        host.Services.GetRequiredService<MeterProvider>();
        using var meter = new Meter("Some.Other.Library");

        meter.CreateCounter<long>("calls").Enabled.Should().BeFalse();
    }

    private static IHost Host(string? otlpEndpoint = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        if (otlpEndpoint != null)
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = otlpEndpoint;
        builder.AddServiceDefaults();
        return builder.Build();
    }
}
