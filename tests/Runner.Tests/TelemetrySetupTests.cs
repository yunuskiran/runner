using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using Runner.Host;
using Xunit;
namespace Runner.Tests;

public sealed class TelemetrySetupTests
{
    internal sealed class CapturingLogger : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries = new();
        private string category = "";
        public ILogger CreateLogger(string categoryName) => new CapturingLogger { category = categoryName, Shared = this };
        private CapturingLogger? Shared;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            (Shared ?? this).Entries.Enqueue((logLevel, category, formatter(state, exception)));
        public void Dispose() { }
    }

    internal static HostApplicationBuilder Builder(params (string Key, string? Value)[] settings)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings.Select(x => KeyValuePair.Create(x.Key, x.Value)));
        return builder;
    }

    [Fact] public void Azure_exporter_is_off_by_default()
    {
        var builder = Builder();
        var plan = TelemetrySetup.Configure(builder);
        Assert.False(plan.AzureMonitor);
        Assert.Empty(plan.Warnings);
        using var host = builder.Build();
        Assert.NotNull(host.Services.GetRequiredService<TracerProvider>());
    }

    [Fact] public async Task Invalid_connection_string_does_not_stop_the_host()
    {
        var builder = Builder(("Telemetry:AzureMonitor:Enabled", "true"), ("Telemetry:AzureMonitor:ConnectionString", "not-a-connection-string"));
        var plan = TelemetrySetup.Configure(builder);
        var logs = new CapturingLogger();
        builder.Logging.AddProvider(logs);
        Assert.False(plan.AzureMonitor);
        using var host = builder.Build();
        await host.StartAsync();
        Assert.NotNull(host.Services.GetRequiredService<TracerProvider>());
        await host.StopAsync();
        var warning = Assert.Single(logs.Entries, x => x.Level == LogLevel.Warning && x.Message.Contains("Azure Monitor"));
        Assert.DoesNotContain("not-a-connection-string", warning.Message); // never echo the configured value
    }

    [Fact] public async Task Well_formed_connection_string_enables_the_azure_exporter()
    {
        var builder = Builder(("Telemetry:AzureMonitor:Enabled", "true"),
            ("Telemetry:AzureMonitor:ConnectionString", "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://127.0.0.1:1/"));
        var plan = TelemetrySetup.Configure(builder);
        Assert.True(plan.AzureMonitor);
        using var host = builder.Build();
        await host.StartAsync();
        Assert.NotNull(host.Services.GetRequiredService<TracerProvider>());
        await host.StopAsync();
    }

    [Fact] public async Task Duplicate_keys_in_the_connection_string_do_not_stop_the_host()
    {
        var builder = Builder(("Telemetry:AzureMonitor:Enabled", "true"),
            ("Telemetry:AzureMonitor:ConnectionString", "InstrumentationKey=00000000-0000-0000-0000-000000000000;instrumentationkey=00000000-0000-0000-0000-000000000001"));
        var plan = TelemetrySetup.Configure(builder);
        Assert.False(plan.AzureMonitor);
        Assert.Single(plan.Warnings);
        using var host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();
    }

    /// <summary>A local OTLP/HTTP collector; binding retries if another process takes the probed port first.</summary>
    private sealed class FakeCollector : IDisposable
    {
        private readonly System.Net.HttpListener listener = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Paths = new();
        public readonly int Port;
        public FakeCollector()
        {
            for (var attempt = 0; ; attempt++)
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start(); Port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
                listener.Prefixes.Clear(); listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                try { listener.Start(); break; } catch (System.Net.HttpListenerException) when (attempt < 10) { }
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    while (listener.IsListening)
                    {
                        var call = await listener.GetContextAsync();
                        Paths.Enqueue(call.Request.Url!.AbsolutePath);
                        call.Response.StatusCode = 200; call.Response.Close();
                    }
                }
                catch (Exception e) when (e is ObjectDisposedException or System.Net.HttpListenerException or InvalidOperationException) { } // stopped
            });
        }
        public async Task WaitFor(string path)
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(15); !Paths.Contains(path); await Task.Delay(50))
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"no request to {path}; saw [{string.Join(", ", Paths)}]");
        }
        public void Dispose() { listener.Stop(); listener.Close(); }
    }

    private static void FailedJob(IHost host)
    {
        var provider = host.Services.GetRequiredService<TracerProvider>();
        System.Diagnostics.Activity.Current = null;
        using (var root = Runner.Engine.Worker.Activities.StartActivity("job.execute")!) root.SetTag("runner.outcome", "handler_failed");
        provider.ForceFlush();
    }

    [Fact] public async Task Otlp_trace_exporter_reads_its_endpoint_from_configuration()
    {
        using var collector = new FakeCollector();
        // appsettings, not environment variables: the host's configuration is the source.
        var builder = Builder(("Telemetry:OtlpEnabled", "true"), ("OTEL_EXPORTER_OTLP_ENDPOINT", $"http://127.0.0.1:{collector.Port}"), ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"));
        TelemetrySetup.Configure(builder);
        using var host = builder.Build();
        FailedJob(host);
        await collector.WaitFor("/v1/traces");
    }

    [Fact] public async Task Otlp_trace_specific_endpoint_is_used_as_given()
    {
        using var collector = new FakeCollector();
        var builder = Builder(("Telemetry:OtlpEnabled", "true"), ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"),
            ("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", $"http://127.0.0.1:{collector.Port}/custom/traces"));
        TelemetrySetup.Configure(builder);
        using var host = builder.Build();
        FailedJob(host);
        await collector.WaitFor("/custom/traces");
    }
}
