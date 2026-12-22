using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
namespace Runner.AppHook
{
    /// <summary>
    /// Collects the application's spans that belong to the job's trace. Runner accepts allow-listed tags only and replaces
    /// names that could carry data, so this side sends source names rather than display names.
    /// </summary>
    internal sealed class Tracing
    {
        private const int MaxSpans = 256;
        private static readonly ActivitySource Source = new("Runner.App");
        private readonly Relay relay;
        private readonly ActivityListener listener;
        private Activity? root;
        private int count;

        private Tracing(Relay relay, ActivityContext parent)
        {
            this.relay = relay;
            listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> o) => o.TraceId == parent.TraceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
                // One slot stays free for app.main, which ends last.
                ActivityStopped = a => { if (a.TraceId == parent.TraceId && (ReferenceEquals(a, root) || Interlocked.Increment(ref count) < MaxSpans)) Send(a); }
            };
        }

        public static Tracing? Start(Relay relay, string? traceParent)
        {
            if (traceParent is null || !ActivityContext.TryParse(traceParent, null, out var parent)) return null;
            var tracing = new Tracing(relay, parent);
            ActivitySource.AddActivityListener(tracing.listener);
            tracing.root = Source.StartActivity("app.main", ActivityKind.Internal, parent);
            return tracing;
        }

        public void Stop(bool failed)
        {
            var main = Interlocked.Exchange(ref root, null);
            if (main is null) return;
            root = main;
            if (main.Duration != TimeSpan.Zero) return;
            if (failed) main.SetStatus(ActivityStatusCode.Error);
            main.Stop();
        }

        /// <summary>Starts a command span without making it current: SqlClient reports the end from another context.</summary>
        public Activity? Command(DbCommand? command)
        {
            var current = Activity.Current;
            var span = Source.StartActivity("sql.command", ActivityKind.Client);
            Activity.Current = current;
            span?.SetTag("db.system", "mssql").SetTag("db.operation.name", Operation(command)).SetTag("server.address", command?.Connection?.DataSource);
            return span;
        }

        public static void End(Activity? span, Exception? error)
        {
            if (span is null) return;
            var current = Activity.Current;
            if (error is not null) span.SetTag("error.type", error.GetType().Name).SetStatus(ActivityStatusCode.Error);
            span.Stop();
            Activity.Current = current;
        }

        private static string? Operation(DbCommand? command)
        {
            if (command is null) return null;
            if (command.CommandType == CommandType.StoredProcedure) return "EXECUTE";
            var word = new string(command.CommandText.TrimStart().TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant();
            return word is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "EXEC" or "EXECUTE" or "WITH" or "TRUNCATE" ? word : null;
        }

        private void Send(Activity a) => relay.Send(new { kind = "span", span = new
        {
            Name = a.Source == Source ? a.OperationName : a.OperationName == "System.Net.Http.HttpRequestOut" ? "System.Net.Http" : a.Source.Name,
            StartUtc = a.StartTimeUtc, DurationMs = a.Duration.TotalMilliseconds, Status = a.Status.ToString(),
            Tags = a.TagObjects.Where(t => t.Value is string or int or long or bool).GroupBy(t => t.Key).ToDictionary(t => t.Key, t => t.First().Value!.ToString()!)
        } });
    }

    internal sealed class SqlObserver : IObserver<KeyValuePair<string, object?>>
    {
        private readonly Tracing tracing;
        private readonly ConcurrentDictionary<Guid, Activity?> running = new();
        public SqlObserver(Tracing tracing) => this.tracing = tracing;

        public void OnNext(KeyValuePair<string, object?> item)
        {
            // Event names differ in their prefix: Microsoft.Data.SqlClient or System.Data.SqlClient.
            try
            {
                if (item.Value is null || Read(item.Value, "OperationId") is not Guid id) return;
                if (item.Key.EndsWith(".WriteCommandBefore", StringComparison.Ordinal)) running[id] = tracing.Command(Read(item.Value, "Command") as DbCommand);
                else if (item.Key.EndsWith(".WriteCommandAfter", StringComparison.Ordinal) && running.TryRemove(id, out var done)) Tracing.End(done, null);
                else if (item.Key.EndsWith(".WriteCommandError", StringComparison.Ordinal) && running.TryRemove(id, out var failed)) Tracing.End(failed, Read(item.Value, "Exception") as Exception ?? new Exception());
            }
            catch (Exception) { } // Tracing must not change what the application does.
        }
        private static object? Read(object source, string name) => source.GetType().GetProperty(name)?.GetValue(source);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
