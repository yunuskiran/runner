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

    [Fact] public async Task Otlp_trace_exporter_reads_its_endpoint_from_configuration()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var collector = new System.Net.HttpListener();
        collector.Prefixes.Add($"http://127.0.0.1:{port}/");
        collector.Start();
        var traces = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            while (collector.IsListening)
            {
                var call = await collector.GetContextAsync();
                if (call.Request.Url!.AbsolutePath == "/v1/traces") traces.TrySetResult();
                call.Response.StatusCode = 200; call.Response.Close();
            }
        });
        // appsettings, not environment variables: the host's configuration is the source.
        var builder = Builder(("Telemetry:OtlpEnabled", "true"), ("OTEL_EXPORTER_OTLP_ENDPOINT", $"http://127.0.0.1:{port}"), ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"));
        TelemetrySetup.Configure(builder);
        using var host = builder.Build();
        var provider = host.Services.GetRequiredService<TracerProvider>();
        System.Diagnostics.Activity.Current = null;
        using (var root = Runner.Engine.Worker.Activities.StartActivity("job.execute")!) root.SetTag("runner.outcome", "handler_failed");
        provider.ForceFlush();
        await traces.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
