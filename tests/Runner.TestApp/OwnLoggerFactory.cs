using Microsoft.Extensions.Logging;

/// <summary>A logging library with its own factory that writes to a file and to the console and ignores registered providers.</summary>
internal sealed class OwnLoggerFactory(string file) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new OwnLogger(file);
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() => File.AppendAllText(file, "closed\n");

    private sealed class OwnLogger(string file) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            File.AppendAllText(file, formatter(state, exception) + "\n"); Console.WriteLine("[own] " + formatter(state, exception));
        }
    }
}
