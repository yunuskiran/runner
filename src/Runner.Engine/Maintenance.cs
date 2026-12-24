using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>A time in which Runner starts nothing. Running jobs finish; everything else waits until the end.</summary>
public sealed class MaintenanceWindow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class MaintenanceService(IDbContextFactory<RunnerDb> factory)
{
    public const int MaxWindows = 50, MaxDays = 31;

    public static Task<bool> ActiveAsync(RunnerDb db, DateTime now, CancellationToken ct) => db.MaintenanceWindows.AnyAsync(x => x.FromUtc <= now && x.ToUtc > now, ct);

    /// <summary>The window in progress, if any, and those still to come.</summary>
    public async Task<List<MaintenanceWindow>> ListAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.MaintenanceWindows.AsNoTracking().Where(x => x.ToUtc > now).OrderBy(x => x.FromUtc).ThenBy(x => x.Id).Take(MaxWindows).ToListAsync(ct);
    }

    /// <exception cref="ArgumentException">The input is not valid; the message is for the operator.</exception>
    public async Task<MaintenanceWindow> AddAsync(DateTime from, DateTime to, string? note, DateTime now, CancellationToken ct)
    {
        if (to <= from) throw new ArgumentException("The end must be after the start");
        if (to <= now) throw new ArgumentException("The end is in the past");
        if (to - from > TimeSpan.FromDays(MaxDays)) throw new ArgumentException($"At most {MaxDays} days are possible");
        if (note?.Length > 200 || note?.Any(char.IsControl) == true) throw new ArgumentException("The note can have at most 200 characters");
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.MaintenanceWindows.CountAsync(x => x.ToUtc > now, ct) >= MaxWindows) throw new ArgumentException($"At most {MaxWindows} times can be planned");
        var window = new MaintenanceWindow { FromUtc = from, ToUtc = to, Note = note, CreatedUtc = now };
        db.MaintenanceWindows.Add(window); await db.SaveChangesAsync(ct);
        return window;
    }

    /// <summary>Ends the window now, or removes one that has not begun. What has already passed stays: deadlines are counted without it.</summary>
    public async Task<bool> EndAsync(Guid id, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.MaintenanceWindows.Where(x => x.Id == id && x.FromUtc >= now).ExecuteDeleteAsync(ct) +
            await db.MaintenanceWindows.Where(x => x.Id == id && x.FromUtc < now && x.ToUtc > now).ExecuteUpdateAsync(s => s.SetProperty(x => x.ToUtc, now), ct) > 0;
    }

    /// <summary>Windows that may touch a time from <paramref name="since"/> on.</summary>
    internal static Task<List<MaintenanceWindow>> SinceAsync(RunnerDb db, DateTime since, CancellationToken ct) =>
        db.MaintenanceWindows.AsNoTracking().Where(x => x.ToUtc > since).OrderBy(x => x.FromUtc).ToListAsync(ct);

    /// <summary>Moves a deadline by the maintenance between its start and itself. The windows are ordered by their start.</summary>
    public static DateTime Extend(DateTime from, DateTime until, IEnumerable<MaintenanceWindow> windows)
    {
        foreach (var window in windows)
        {
            var start = window.FromUtc > from ? window.FromUtc : from;
            if (start >= until || window.ToUtc <= start) continue;
            until += window.ToUtc - start; from = window.ToUtc;
        }
        return until;
    }
}
