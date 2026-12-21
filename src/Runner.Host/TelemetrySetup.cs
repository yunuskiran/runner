using System.Diagnostics;
using Azure.Monitor.OpenTelemetry.Exporter;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
            if (WellFormed(connectionString) && Accepted(connectionString!)) azure = connectionString;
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
        // EF Core command logs carry SQL text: never exported.
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
        var instance = config["Runner:InstanceName"] ?? Environment.MachineName;
        builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("runner", serviceInstanceId: instance, autoGenerateServiceInstanceId: false))
            .WithTracing(t =>
            {
                t.AddSource("Runner"); // job spans only: no HTTP request, health-probe or dashboard-polling spans
                if (!otlp && azure is null) return;
                // The exporters sit behind the tail filter: only failed or slow jobs' traces leave the process.
                var filter = config.GetSection("Telemetry").Get<JobTraceOptions>() ?? new JobTraceOptions();
                // The SDK's options factory reads OTEL_EXPORTER_OTLP_* from the host configuration (appsettings and environment).
                if (otlp) t.AddProcessor(sp => new JobTraceFilter(filter, new OtlpTraceExporter(sp.GetRequiredService<IOptionsMonitor<OtlpExporterOptions>>().Get(Options.DefaultName))));
                if (azure is not null) t.AddProcessor(_ => { var o = new AzureMonitorExporterOptions(); Azure(o); return new JobTraceFilter(filter, new AzureMonitorTraceExporter(o)); });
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
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.Split('=', 2)))
            if (pair.Length != 2 || !parts.TryAdd(pair[0], pair[1])) return false; // a repeated key is ambiguous
        return parts.TryGetValue("InstrumentationKey", out var key) && Guid.TryParse(key, out _) &&
            (!parts.TryGetValue("IngestionEndpoint", out var endpoint) || Uri.TryCreate(endpoint, UriKind.Absolute, out _));
    }

    /// <summary>The exporter's own parser has the last word: one it rejects turns export off instead of failing startup.</summary>
    private static bool Accepted(string connectionString)
    {
        try { using var probe = new AzureMonitorTraceExporter(new AzureMonitorExporterOptions { ConnectionString = connectionString, DisableOfflineStorage = true }); return true; }
        catch (Exception) { return false; }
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
