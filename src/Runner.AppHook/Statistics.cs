using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;
namespace Runner.AppHook
{
    /// <summary>
    /// Counts SQL commands and HTTP requests, never their text or address. Independent of tracing. HTTP and Npgsql are counted
    /// through their event sources: listening to the diagnostic source of HttpClient would add a trace header to every request.
    /// </summary>
    internal sealed class Statistics : EventListener
    {
        // Static: the base constructor reports existing event sources before this class has its fields.
        private static long driver, entityFramework, http;
        private static int sent;

        protected override void OnEventSourceCreated(EventSource source)
        {
            try { if (source.Name is "System.Net.Http" or "Npgsql" or "Npgsql.Sql") EnableEvents(source, EventLevel.Informational); }
            catch (Exception) { } // Counting must not change what the application does.
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName == "RequestStart" && e.EventSource.Name == "System.Net.Http") Interlocked.Increment(ref http);
            else if (e.EventName == "CommandStart" && e.EventSource.Name is "Npgsql" or "Npgsql.Sql") Interlocked.Increment(ref driver);
        }

        /// <summary>Entity Framework runs its commands through a driver that may be counted as well, so the larger number is used.</summary>
        public static void Send(Relay relay)
        {
            if (Interlocked.Exchange(ref sent, 1) == 0)
                relay.Send(new { kind = "stats", sql = Math.Max(Interlocked.Read(ref driver), Interlocked.Read(ref entityFramework)), http = Interlocked.Read(ref http) });
        }

        public static void Watch(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener") listener.Subscribe(new Counter(sql: true), name => name.EndsWith(".WriteCommandBefore", StringComparison.Ordinal));
            else if (listener.Name == "Microsoft.EntityFrameworkCore") listener.Subscribe(new Counter(sql: false), name => name == Executing);
        }

        private const string Executing = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
        private sealed class Counter : IObserver<KeyValuePair<string, object?>>
        {
            private readonly bool sql;
            public Counter(bool sql) => this.sql = sql;
            public void OnNext(KeyValuePair<string, object?> item)
            {
                // Another subscriber may have asked for more events than this one.
                if (sql && item.Key.EndsWith(".WriteCommandBefore", StringComparison.Ordinal)) Interlocked.Increment(ref driver);
                else if (!sql && item.Key == Executing) Interlocked.Increment(ref entityFramework);
            }
            public void OnCompleted() { }
            public void OnError(Exception error) { }
        }
    }
}
