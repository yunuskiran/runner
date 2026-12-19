using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Runner.Host;
using Xunit;
namespace Runner.Tests;

/// <summary>Collects what an exporter would send, by name only (the SDK reuses metric and log objects).</summary>
internal sealed class Collector<T>(Func<T, string> name) : BaseExporter<T> where T : class
{
    public readonly ConcurrentQueue<string> Names = new();
    public string? Service;
    public override ExportResult Export(in Batch<T> batch)
    {
        Service = ParentProvider?.GetResource().Attributes.FirstOrDefault(a => a.Key == "service.name").Value as string;
        foreach (var item in batch) Names.Enqueue(name(item));
        return ExportResult.Success;
    }
}

public sealed class TelemetryExportTests
{
    [Fact] public async Task Only_runner_metrics_are_exported()
    {
        var builder = TelemetrySetupTests.Builder();
        TelemetrySetup.Configure(builder);
        var exported = new Collector<Metric>(m => m.Name);
        builder.Services.ConfigureOpenTelemetryMeterProvider(m => m.AddReader(new BaseExportingMetricReader(exported)));
        using var host = builder.Build();
        await host.StartAsync();
        using (var runner = new Meter("Runner")) runner.CreateCounter<long>("runner.test.probe").Add(1);
        using (var other = new Meter("Other.Library")) other.CreateCounter<long>("other.probe").Add(1);
        GC.Collect();
        host.Services.GetRequiredService<MeterProvider>().ForceFlush();
        await host.StopAsync();
        Assert.Contains("runner.test.probe", exported.Names);
        Assert.All(exported.Names, name => Assert.StartsWith("runner.", name)); // no process.runtime.*, dotnet.*, http.server.*
    }

    [Fact] public async Task Http_requests_produce_no_exported_spans()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        TelemetrySetup.Configure(builder);
        var exported = new Collector<Activity>(a => $"{a.Source.Name}|{a.Kind}|{a.DisplayName}");
        builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddProcessor(new SimpleActivityExportProcessor(exported)));
        await using var app = builder.Build();
        app.MapGet("/health/live", () => "ok");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using (var http = new HttpClient()) Assert.Equal("ok", await http.GetStringAsync(address + "/health/live"));
        using (var source = new ActivitySource("Runner")) source.StartActivity("telemetry.test.probe")?.Stop();
        app.Services.GetRequiredService<TracerProvider>().ForceFlush();
        await app.StopAsync();
        Assert.Contains(exported.Names, x => x.EndsWith("|telemetry.test.probe"));
        Assert.All(exported.Names, x => Assert.StartsWith("Runner|", x));
        Assert.DoesNotContain(exported.Names, x => x.Contains("|Server|"));
    }

    [Fact] public async Task Only_warning_logs_are_exported()
    {
        var builder = TelemetrySetupTests.Builder();
        TelemetrySetup.Configure(builder);
        var exported = new Collector<LogRecord>(r => $"{r.LogLevel}|{r.FormattedMessage}");
        builder.Logging.AddOpenTelemetry(o => o.AddProcessor(new SimpleLogRecordExportProcessor(exported)));
        using var host = builder.Build();
        await host.StartAsync();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Runner.Test");
        logger.LogInformation("routine probe");
        logger.LogWarning("warning probe");
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogError("Failed executing DbCommand: SELECT secret FROM t");
        Assert.Contains("Warning|warning probe", exported.Names);
        Assert.DoesNotContain(exported.Names, x => x.Contains("SELECT")); // EF command logs carry SQL text
        Assert.DoesNotContain(exported.Names, x => x.Contains("routine probe"));
        await host.StopAsync();
    }
}
