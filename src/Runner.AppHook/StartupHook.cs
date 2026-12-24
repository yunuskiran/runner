using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Runner.AppHook;

/// <summary>
/// .NET startup hook (DOTNET_STARTUP_HOOKS): runs before the application's Main and connects it to the Runner job that started
/// it. The name, the missing namespace and Initialize() are required by the runtime. It must never fail the application.
/// </summary>
internal static class StartupHook
{
    private static Statistics? statistics; // keeps the listener alive

    public static void Initialize()
    {
        try
        {
            var pipe = Take("RUNNER_HOOK_PIPE");
            var settings = Take("RUNNER_HOOK_SETTINGS");
            // Programs started by the application must not load the hook again.
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", Take("RUNNER_HOOK_PREVIOUS"));
            if (string.IsNullOrEmpty(pipe)) return;
            var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out);
            client.Connect(3000);
            var relay = new Relay(client);
            var tracing = Tracing.Start(relay, Environment.GetEnvironmentVariable("TRACEPARENT"));
            statistics = new Statistics();
            DiagnosticListener.AllListeners.Subscribe(new Listeners(relay, tracing,
                settings is null ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(settings)!));
            AppDomain.CurrentDomain.UnhandledException += (_, _) => tracing?.Stop(failed: true);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { tracing?.Stop(failed: Environment.ExitCode != 0); Statistics.Send(relay); };
        }
        catch (Exception e) { Console.Error.WriteLine("Runner could not attach to this application: " + e.GetType().Name); }
    }

    private static string? Take(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, null);
        return value;
    }
}

namespace Runner.AppHook
{
    /// <summary>One JSON object per line to the Runner worker. Writes are synchronous, so nothing is lost when the process ends.</summary>
    internal sealed class Relay
    {
        private readonly object gate = new();
        private readonly StreamWriter writer;
        private bool broken;
        public Relay(Stream stream) => writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

        public void Send(object message)
        {
            // Called from the application's logging and tracing: whatever goes wrong here must stay here.
            try
            {
                var line = JsonSerializer.Serialize(message);
                lock (gate) if (!broken) writer.WriteLine(line);
            }
            catch (Exception) { broken = true; }
        }
    }

    /// <summary>Notices the .NET host while it is being built, and SqlClient commands.</summary>
    internal sealed class Listeners : IObserver<DiagnosticListener>
    {
        private readonly Relay relay; private readonly Tracing? tracing; private readonly Dictionary<string, string> settings;
        public Listeners(Relay relay, Tracing? tracing, Dictionary<string, string> settings) { this.relay = relay; this.tracing = tracing; this.settings = settings; }

        public void OnNext(DiagnosticListener listener)
        {
            Statistics.Watch(listener);
            if (listener.Name == "Microsoft.Extensions.Hosting") listener.Subscribe(new HostObserver(this));
            else if (listener.Name == "SqlClientDiagnosticListener" && tracing is not null) listener.Subscribe(new SqlObserver(tracing));
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }

        private sealed class HostObserver : IObserver<KeyValuePair<string, object?>>
        {
            private readonly Listeners owner;
            public HostObserver(Listeners owner) => this.owner = owner;
            public void OnNext(KeyValuePair<string, object?> item)
            {
                if (item.Key != "HostBuilding" || item.Value is null) return;
                // HostAttach touches Microsoft.Extensions types, which exist only when the application uses them.
                try { HostAttach.Configure(item.Value, owner.relay, owner.settings); }
                catch (Exception e) { Console.Error.WriteLine("Runner could not attach to the application host: " + e.GetType().Name); }
            }
            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }
    }
}
