using System.Diagnostics;
using Azure.Monitor.OpenTelemetry.Exporter;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
namespace Runner.Host;

/// <summary>What <see cref="TelemetrySetup.Configure"/> turned on, and the warnings it logs at startup.</summary>
public sealed record TelemetryPlan(bool AzureMonitor, bool Otlp, IReadOnlyList<string> Warnings);

/// <summary>
/// Logging, tracing and metrics for the host. Exporters are opt-in: OTLP with <c>Telemetry:OtlpEnabled</c>, Azure Monitor
/// (Application Insights / Log Analytics) with <c>Telemetry:AzureMonitor:Enabled</c>. The Azure connection string comes from
/// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> or <c>Telemetry:AzureMonitor:ConnectionString</c> and is never logged. A
/// missing or malformed one disables the exporter with a startup warning instead of stopping the host.
/// </summary>
public static class TelemetrySetup
{
    public static TelemetryPlan Configure(IHostApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var otlp = config.GetValue<bool>("Telemetry:OtlpEnabled");
        var warnings = new List<string>();
        string? azure = null;
        if (config.GetValue<bool>("Telemetry:AzureMonitor:Enabled"))
        {
            var connectionString = config["Telemetry:AzureMonitor:ConnectionString"] ?? Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");
            if (WellFormed(connectionString)) azure = connectionString;
            else warnings.Add("Azure Monitor export is enabled but the connection string is missing or malformed; telemetry stays local.");
        }
        void Azure(AzureMonitorExporterOptions o) { o.ConnectionString = azure; o.DisableOfflineStorage = true; } // no files: retry briefly in memory, then drop

        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o => { o.IncludeScopes = true; o.TimestampFormat = "O"; });
        builder.Logging.AddOpenTelemetry(o =>
        {
            o.IncludeScopes = true; o.IncludeFormattedMessage = true;
            if (otlp) o.AddOtlpExporter();
            if (azure is not null) o.AddAzureMonitorLogExporter(Azure);
        });
        // Exported logs are warnings and errors; the console keeps everything and job logs stay in the database.
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(null, LogLevel.Warning);
        var instance = config["Runner:InstanceName"] ?? Environment.MachineName;
        builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("runner", serviceInstanceId: instance, autoGenerateServiceInstanceId: false))
            .WithTracing(t =>
            {
                t.AddSource("Runner"); // job spans only: no HTTP request, health-probe or dashboard-polling spans
                if (!otlp && azure is null) return;
                // The exporters sit behind the tail filter: only failed or slow jobs' traces leave the process.
                var filter = config.GetSection("Telemetry").Get<JobTraceOptions>() ?? new JobTraceOptions();
                t.AddProcessor(_ =>
                {
                    var exporters = new List<BaseProcessor<Activity>>();
                    if (otlp) exporters.Add(new BatchActivityExportProcessor(new OtlpTraceExporter(new OtlpExporterOptions())));
                    if (azure is not null) { var o = new AzureMonitorExporterOptions(); Azure(o); exporters.Add(new BatchActivityExportProcessor(new AzureMonitorTraceExporter(o))); }
                    return new JobTraceFilter(filter, new CompositeProcessor<Activity>(exporters));
                });
            })
            .WithMetrics(m =>
            {
                m.AddMeter("Runner"); // runner.jobs.* and runner.dbqueue.* only: no runtime, GC, process or HTTP server metrics
                if (otlp) m.AddOtlpExporter();
                if (azure is not null) m.AddAzureMonitorMetricExporter(Azure);
            });
        if (warnings.Count > 0) builder.Services.AddHostedService(sp => new StartupWarnings(warnings, sp.GetRequiredService<ILogger<TelemetryPlan>>()));
        return new TelemetryPlan(azure is not null, otlp, warnings);
    }

    /// <summary>Needs an <c>InstrumentationKey</c> GUID; an <c>IngestionEndpoint</c>, when present, must be an absolute URL.</summary>
    internal static bool WellFormed(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1], StringComparer.OrdinalIgnoreCase);
        return parts.TryGetValue("InstrumentationKey", out var key) && Guid.TryParse(key, out _) &&
            (!parts.TryGetValue("IngestionEndpoint", out var endpoint) || Uri.TryCreate(endpoint, UriKind.Absolute, out _));
    }

    private sealed class StartupWarnings(IReadOnlyList<string> warnings, ILogger logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (var warning in warnings) logger.LogWarning("{Warning}", warning);
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
