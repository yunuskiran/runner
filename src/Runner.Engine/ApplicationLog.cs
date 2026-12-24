using System.Text;
namespace Runner.Engine;

/// <summary>
/// Writes an application's output to the job log while it runs. The journal keeps a bounded number of entries per attempt, so
/// lines are combined: a new entry is written after a second at first and less often later in a long run. When the entries
/// are used up, the newest lines are kept in memory and written at the end, because the last lines usually hold the error.
/// </summary>
public sealed class ApplicationLog : IAsyncDisposable
{
    public const int MaxEntry = 3900;
    /// <summary>Entries written while running, and entries kept for the end. Together below the journal's limit per attempt.</summary>
    public const int LiveEntries = 175, FinalEntries = 15;
    private readonly Func<string, string, CancellationToken, Task>? write;
    private readonly Lock gate = new();
    private readonly LinkedList<(string Level, string Text)> pending = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task pump;
    private TaskCompletionSource full = New();
    private int pendingChars, entries; private long dropped; private bool lost, closed;

    /// <summary>What the application did in this run: counts by name, and up to <see cref="UsualRuns.MaxWarnings"/> + 1 different warnings.</summary>
    public Dictionary<string, double> Measures { get; } = new() { [UsualRuns.LogLines] = 0, [UsualRuns.Warnings] = 0 };
    public Dictionary<string, string> Warnings { get; } = [];
    public Dictionary<string, double> Counts() { lock (gate) return new(Measures); }
    public void Measure(string name, double value) { lock (gate) Measures[name] = value; }

    public ApplicationLog(Func<string, string, CancellationToken, Task>? write)
    { this.write = write; pump = write is null ? Task.CompletedTask : Task.Run(PumpAsync); }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IReadOnlyList<string> hidden = [];
    /// <summary>Secret values given to the application; they are replaced when it prints them.</summary>
    public void Hide(IReadOnlyList<string> values) => hidden = values;
    public static string Hide(string text, IReadOnlyList<string> values)
    {
        // Shorter values would blank out ordinary words and numbers.
        foreach (var value in values.Where(x => x.Length >= 4).OrderByDescending(x => x.Length)) text = text.Replace(value, "***", StringComparison.Ordinal);
        return text;
    }

    private IReadOnlyList<string> failOn = [];
    /// <summary>Texts that mean the run failed.</summary>
    public void FailOn(IReadOnlyList<string> texts) => failOn = texts;
    /// <summary>The first rule that this run broke.</summary>
    public (string Code, string Text)? Broken { get; private set; }
    public void Break(string code, string text) { lock (gate) Broken ??= (code, text); }

    public void Add(string level, string text)
    {
        text = Hide(text, hidden);
        if (Broken is null && failOn.FirstOrDefault(x => text.Contains(x, StringComparison.Ordinal)) is { } sign)
            Break("output_shows_failure", $"The output contains \"{sign}\", which means failure for this application: {(text.Length > 300 ? text[..300] + "…" : text)}");
        if (write is null) return;
        lock (gate)
        {
            Measures[UsualRuns.LogLines]++;
            if (level is "Warning" or "Error")
            {
                Measures[UsualRuns.Warnings]++;
                if (Warnings.Count <= UsualRuns.MaxWarnings) Warnings.TryAdd(UsualRuns.Normalize(text), text.Length > 1000 ? text[..1000] : text);
            }
            for (var i = 0; i < text.Length; i += MaxEntry)
            {
                var part = text.Substring(i, Math.Min(MaxEntry, text.Length - i));
                pending.AddLast((level, part)); pendingChars += part.Length + 1;
            }
            // Memory stays bounded while the database is slower than the application.
            var limit = entries < LiveEntries ? (LiveEntries - entries + FinalEntries) * MaxEntry : FinalEntries * MaxEntry;
            while (pendingChars > limit) { pendingChars -= pending.First!.Value.Text.Length + 1; pending.RemoveFirst(); dropped++; }
            if (pendingChars >= MaxEntry) full.TrySetResult();
        }
    }

    /// <summary>One second for the first entries, then growing so that the live entries last for several hours.</summary>
    public static TimeSpan Interval(int entry) => TimeSpan.FromSeconds(Math.Pow(1.06, Math.Max(0, entry - 55)));

    private async Task PumpAsync()
    {
        while (!stop.IsCancellationRequested && entries < LiveEntries)
        {
            Task signal; lock (gate) signal = full.Task;
            // The first line should appear at once; afterwards wait for more lines or a full entry.
            await Task.WhenAny(signal, Task.Delay(Interval(entries), stop.Token));
            if (!stop.IsCancellationRequested && !await WriteAsync(default)) return;
        }
    }

    private async Task<bool> WriteAsync(CancellationToken ct)
    {
        var text = new StringBuilder(); var level = "Information";
        lock (gate)
        {
            if (dropped > 0) { text.Append('[').Append(dropped).Append(" lines are missing here: the log of one run is limited]"); dropped = 0; }
            // An entry has one level. Lines of different levels get their own entries as long as entries are not scarce.
            var split = entries < 100 && pending.Count < 50; var start = pending.First?.Value.Level;
            while (pending.First is { } first && (!split || first.Value.Level == start) && (text.Length == 0 || text.Length + first.Value.Text.Length < MaxEntry))
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(first.Value.Text);
                if (first.Value.Level == "Error" || (first.Value.Level == "Warning" && level != "Error")) level = first.Value.Level;
                pendingChars -= first.Value.Text.Length + 1; pending.RemoveFirst();
            }
            if (pendingChars < MaxEntry && full.Task.IsCompleted) full = New();
        }
        if (text.Length == 0) return true;
        entries++;
        // A lost lease ends the log. Another failure loses this entry only: it must not fail an application that is running well.
        try { await write!(level, text.ToString(), ct); return true; }
        catch (OperationCanceledException) { return !(lost = true); }
        catch (Exception) { return true; }
    }

    public async ValueTask DisposeAsync()
    {
        if (closed) return;
        closed = true;
        await stop.CancelAsync();
        try { await pump; } catch (OperationCanceledException) { }
        if (write is null || lost) { stop.Dispose(); return; }
        KeepNewest(LiveEntries + FinalEntries - entries);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (entries < LiveEntries + FinalEntries + 2 && !lost)
        {
            lock (gate) if (pending.Count == 0) break;
            await WriteAsync(limit.Token);
        }
        stop.Dispose();
    }

    /// <summary>Drops the oldest lines that do not fit into the remaining entries. Long lines can leave entries partly empty.</summary>
    private void KeepNewest(int available)
    {
        lock (gate)
        {
            var used = 1; var length = 0; var line = pending.Last;
            for (; line is not null; line = line.Previous)
            {
                if (length > 0 && length + line.Value.Text.Length + 1 >= MaxEntry) { used++; length = 0; }
                if (used > available) break;
                length += line.Value.Text.Length + 1;
            }
            if (line is null) return;
            for (var last = false; !last; dropped++) { last = pending.First == line; pendingChars -= pending.First!.Value.Text.Length + 1; pending.RemoveFirst(); }
        }
    }
}
