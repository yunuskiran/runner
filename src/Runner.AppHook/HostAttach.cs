using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Runner.AppHook
{
    internal static class HostAttach
    {
        /// <summary>Adds the job's settings as the last configuration source and Runner as a log provider.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Configure(object host, Relay relay, Dictionary<string, string> settings)
        {
            if (host is not IHostBuilder builder) return;
            if (settings.Count > 0) builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings!));
            builder.ConfigureServices((_, services) =>
            {
                // The console is read by Runner too: keeping its provider would record every message twice.
                foreach (var console in services.Where(x => x.ServiceType == typeof(ILoggerProvider) &&
                    x.ImplementationType?.FullName == "Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider").ToList()) services.Remove(console);
                services.AddSingleton<ILoggerProvider>(new RelayLoggerProvider(relay));
            });
        }
    }

    [ProviderAlias("Runner")]
    internal sealed class RelayLoggerProvider : ILoggerProvider
    {
        private readonly Relay relay;
        public RelayLoggerProvider(Relay relay) => this.relay = relay;
        public ILogger CreateLogger(string categoryName) => new RelayLogger(relay, categoryName);
        public void Dispose() { }

        private sealed class RelayLogger : ILogger
        {
            private const int MaxText = 16000;
            private readonly Relay relay; private readonly string category;
            public RelayLogger(Relay relay, string category) { this.relay = relay; this.category = category; }
            public IDisposable BeginScope<TState>(TState state) => Scope.Instance;
            public bool IsEnabled(LogLevel level) => level != LogLevel.None;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = category + ": " + formatter(state, exception) + (exception is null ? "" : Environment.NewLine + exception);
                relay.Send(new { kind = "log", level = level.ToString(), time = DateTime.UtcNow, text = text.Length <= MaxText ? text : text.Substring(0, MaxText) });
            }
            private sealed class Scope : IDisposable { public static readonly Scope Instance = new(); public void Dispose() { } }
        }
    }
}
