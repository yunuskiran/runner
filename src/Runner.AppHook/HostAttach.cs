using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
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
                try { AddLogging(services, relay); }
                catch (Exception e) { Console.Error.WriteLine("Runner could not attach to the application's logging: " + e.GetType().Name); }
            });
        }

        private static void AddLogging(IServiceCollection services, Relay relay)
        {
            // The console is read by Runner too: keeping its provider would record every message twice.
            foreach (var console in services.Where(x => x.ServiceType == typeof(ILoggerProvider) &&
                x.ImplementationType?.FullName == "Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider").ToList()) services.Remove(console);
            var provider = new RelayLoggerProvider(relay);
            var factory = services.LastOrDefault(x => x.ServiceType == typeof(ILoggerFactory));
            if (factory is null || factory.ImplementationType == typeof(LoggerFactory)) { services.AddSingleton<ILoggerProvider>(provider); return; }
            // Serilog and others replace the factory and ignore registered providers, so Runner goes in front of it.
            LoggingConsole.Install();
            services.AddSingleton<ILoggerFactory>(s => new TeeLoggerFactory(factory.ImplementationInstance as ILoggerFactory ?? (ILoggerFactory)(factory.ImplementationFactory?.Invoke(s) ??
                ActivatorUtilities.CreateInstance(s, factory.ImplementationType!)), factory.ImplementationInstance is null, provider));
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

    /// <summary>Gives every message to the application's own logging library and to Runner. The library's levels decide what is recorded.</summary>
    internal sealed class TeeLoggerFactory : ILoggerFactory
    {
        private readonly ILoggerFactory own; private readonly bool dispose; private readonly RelayLoggerProvider runner;
        public TeeLoggerFactory(ILoggerFactory own, bool dispose, RelayLoggerProvider runner) { this.own = own; this.dispose = dispose; this.runner = runner; }
        public ILogger CreateLogger(string categoryName) => new Tee(own.CreateLogger(categoryName), runner.CreateLogger(categoryName));
        public void AddProvider(ILoggerProvider provider) => own.AddProvider(provider);
        public void Dispose() { if (dispose) own.Dispose(); }

        private sealed class Tee : ILogger
        {
            private readonly ILogger own, runner;
            public Tee(ILogger own, ILogger runner) { this.own = own; this.runner = runner; }
            public IDisposable BeginScope<TState>(TState state) => own.BeginScope(state);
            public bool IsEnabled(LogLevel level) => own.IsEnabled(level);
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (own.IsEnabled(level)) runner.Log(level, eventId, state, exception, formatter);
                var outer = LoggingConsole.Muted; LoggingConsole.Muted = true;
                try { own.Log(level, eventId, state, exception, formatter); } finally { LoggingConsole.Muted = outer; }
            }
        }
    }

    /// <summary>Drops what the logging library writes to the console during a log call: Runner already has that message.</summary>
    internal sealed class LoggingConsole : TextWriter
    {
        [ThreadStatic] public static bool Muted;
        private readonly TextWriter target;
        private LoggingConsole(TextWriter target) : base(target.FormatProvider) => this.target = target;
        public static void Install() { Console.SetOut(new LoggingConsole(Console.Out)); Console.SetError(new LoggingConsole(Console.Error)); }
        public override Encoding Encoding => target.Encoding;
        public override void Write(char value) { if (!Muted) target.Write(value); }
        public override void Write(char[] buffer, int index, int count) { if (!Muted) target.Write(buffer, index, count); }
        public override void Write(string? value) { if (!Muted) target.Write(value); }
        public override void WriteLine(string? value) { if (!Muted) target.WriteLine(value); }
        public override void Flush() => target.Flush();
    }
}
