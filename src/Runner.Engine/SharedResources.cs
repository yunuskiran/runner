using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>
/// Something that only one job may use at a time, such as a database that two imports must not change together. The row is
/// only a lock: who uses it is told by the running job with a valid lease. Claims and renewals lock it first (after a package channel).
/// </summary>
public sealed class SharedResource
{
    public const int MaxName = 64;
    public string Name { get; set; } = "";
    public long Claims { get; set; }

    public static bool Valid(string? name) => name is null || (name.Length is > 0 and <= MaxName && name.Trim() == name && !name.Any(char.IsControl));

    /// <summary>Call inside the transaction that claims or renews.</summary>
    /// <returns>Zero when another claim added the row at the same moment; the next look finds it.</returns>
    internal static async Task<int> LockAsync(RunnerDb db, string name, CancellationToken ct)
    {
        var locked = await db.SharedResources.Where(x => x.Name == name).ExecuteUpdateAsync(s => s.SetProperty(x => x.Claims, x => x.Claims + 1), ct);
        if (locked > 0) return locked;
        var row = db.SharedResources.Add(new SharedResource { Name = name, Claims = 1 });
        // Saving inside a transaction sets a savepoint. The new row is locked by this transaction; whoever comes second gets the error after its end.
        try { await db.SaveChangesAsync(ct); return 1; }
        catch (DbUpdateException) when (!ct.IsCancellationRequested) { return 0; }
        finally { row.State = EntityState.Detached; }
    }
}
