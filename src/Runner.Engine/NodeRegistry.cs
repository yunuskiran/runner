using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Runner.Engine;

public sealed class NodeRegistry(IDbContextFactory<RunnerDb> factory, IOptions<RunnerOptions> options,
    IOptions<OperationOptions> operations, HandlerCatalog catalog, ClusterClock? clock = null)
{
    public DateTime UtcNow => clock?.UtcNow ?? DateTime.UtcNow;
    public string Id { get; } = $"{(options.Value.InstanceName ?? Environment.MachineName)[..Math.Min(80, (options.Value.InstanceName ?? Environment.MachineName).Length)]}:{Guid.NewGuid():N}";
    public NodeCapabilities Capabilities { get; } = NodeCapabilities.Create(operations.Value, options.Value, catalog);
    public volatile bool Draining;
    public DateTime? DrainDeadlineUtc { get; private set; }
    private string[] compatiblePackages = [];
    public string[] CompatiblePackages => Volatile.Read(ref compatiblePackages);
    private string? refreshedStamp;
    private bool packagesLoaded;

    public async Task HeartbeatAsync(int active, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // One pooled connection for the clock sample and heartbeat writes: one connection reset per heartbeat, not two.
        await db.Database.OpenConnectionAsync(ct);
        if (clock is not null && PlainJobCommands.Supported(db) && await BatchedHeartbeatAsync(db, active, ct) is { } owner)
        {
            await RefreshPackagesAsync(db, owner.Value, ct);
            return;
        }
        if (clock is not null) { await clock.SynchronizeAsync(db, ct); now = clock.UtcNow; }
        // Read drain state and the small package-registry marker in one request per heartbeat.
        var snapshot = await (from marker in db.ClusterLeases.AsNoTracking()
            where marker.Name == "packages"
            join worker in db.WorkerNodes on Id equals worker.Id into workers
            from nodeRow in workers.DefaultIfEmpty()
            select new { marker.Owner, Node = nodeRow }).SingleAsync(ct);
        var node = snapshot.Node;
        if (node is null)
        {
            db.WorkerNodes.Add(new WorkerNode { Id = Id, Name = options.Value.InstanceName ?? Environment.MachineName,
                StartedUtc = now, HeartbeatUtc = now, ActiveJobs = active, Concurrency = options.Value.Concurrency,
                CapabilitiesJson = JsonSerializer.Serialize(Capabilities, JsonSerializerOptions.Web) });
            await db.SaveChangesAsync(ct);
        }
        else
        {
            Draining = node.DrainRequested;
            DrainDeadlineUtc = node.DrainDeadlineUtc;
            await db.WorkerNodes.Where(x => x.Id == Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.HeartbeatUtc, now)
                .SetProperty(x => x.ActiveJobs, active).SetProperty(x => x.DrainAcknowledgedUtc, Draining ? now : (DateTime?)null), ct);
        }
        await RefreshPackagesAsync(db, snapshot.Owner, ct);
    }

    private const string SqlServerHeartbeat = """
        SET NOCOUNT ON;
        DECLARE @now datetime2(7) = SYSUTCDATETIME();
        DECLARE @node TABLE ([DrainRequested] bit, [DrainDeadlineUtc] datetime2(7));
        UPDATE [dbo].[WorkerNodes] SET [HeartbeatUtc]=@now, [ActiveJobs]=@active,
          [DrainAcknowledgedUtc]=CASE WHEN [DrainRequested]=1 THEN @now ELSE NULL END
        OUTPUT inserted.[DrainRequested], inserted.[DrainDeadlineUtc] INTO @node
        WHERE [Id]=@id;
        SELECT @now, (SELECT [Owner] FROM [dbo].[ClusterLeases] WHERE [Name]=N'packages'),
          (SELECT TOP 1 [DrainRequested] FROM @node), (SELECT TOP 1 [DrainDeadlineUtc] FROM @node);
        """;

    private const string PostgresHeartbeat = """
        WITH clock AS MATERIALIZED (SELECT clock_timestamp() AS "Now"),
        node AS (
          UPDATE "WorkerNodes" SET "HeartbeatUtc"=(SELECT "Now" FROM clock), "ActiveJobs"=@active,
            "DrainAcknowledgedUtc"=CASE WHEN "DrainRequested" THEN (SELECT "Now" FROM clock) ELSE NULL END
          WHERE "Id"=@id RETURNING "DrainRequested", "DrainDeadlineUtc")
        SELECT (SELECT "Now" FROM clock), (SELECT "Owner" FROM "ClusterLeases" WHERE "Name"='packages'),
          node."DrainRequested", node."DrainDeadlineUtc"
        FROM (SELECT 1) AS one LEFT JOIN node ON TRUE
        """;

    /// <summary>
    /// Clock sample, heartbeat write, drain read and package-marker read in one round trip. The heartbeat time is the
    /// sampled database clock itself. Returns null when this node has no row yet; the EF path then registers it.
    /// </summary>
    private async Task<StrongBox<string?>?> BatchedHeartbeatAsync(RunnerDb db, int active, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = db.Database.IsSqlServer() ? SqlServerHeartbeat : PostgresHeartbeat;
        var id = command.CreateParameter(); id.ParameterName = "id"; id.Value = Id; command.Parameters.Add(id);
        var count = command.CreateParameter(); count.ParameterName = "active"; count.Value = active; command.Parameters.Add(count);
        var started = clock!.StartSample();
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Heartbeat returned no row");
        var sample = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
        clock.Apply(sample, started);
        if (await reader.IsDBNullAsync(2, ct)) return null;
        Draining = reader.GetBoolean(2);
        DrainDeadlineUtc = await reader.IsDBNullAsync(3, ct) ? null : DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc);
        return new StrongBox<string?>(await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1));
    }

    public async Task RefreshPackagesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var stamp = await db.ClusterLeases.Where(x => x.Name == "packages").Select(x => x.Owner).SingleAsync(ct);
        await RefreshPackagesAsync(db, stamp, ct);
    }

    private async Task RefreshPackagesAsync(RunnerDb db, string? stamp, CancellationToken ct)
    {
        if (packagesLoaded && stamp == refreshedStamp) return;
        var versions = await db.PluginPackages.AsNoTracking().OrderBy(x => x.PackageId).ThenBy(x => x.Version)
            .Select(x => new { x.PackageId, x.Version, x.ManifestJson }).Take(10001).ToListAsync(ct);
        if (versions.Count > 10000) throw new InvalidOperationException("Package registry exceeds the supported 10000-version placement limit");
        // Database connections entered in the dashboard exist on every node.
        var stored = await db.Connections.AsNoTracking().Where(x => x.Kind == ConnectionKinds.Database).Select(x => x.Name).ToListAsync(ct);
        var capabilities = Capabilities with { Resources = [.. Capabilities.Resources.Union(stored.Select(x => "connection:" + x))] };
        Volatile.Write(ref compatiblePackages, versions.Where(x => PluginManifest.Parse(x.ManifestJson).Incompatibilities(capabilities).Length == 0)
            .Select(x => x.PackageId + "@" + x.Version).ToArray());
        refreshedStamp = stamp; packagesLoaded = true;
    }

    public async Task<bool> LeadAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var until = now.AddSeconds(Math.Max(30, options.Value.NodeHeartbeatSeconds * 3));
        if (await db.ClusterLeases.Where(x => x.Name == "scheduler" && (x.Owner == Id || x.UntilUtc <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Owner, Id).SetProperty(x => x.UntilUtc, until), ct) == 1) return true;
        if (await db.ClusterLeases.AnyAsync(x => x.Name == "scheduler", ct)) return false;
        db.ClusterLeases.Add(new ClusterLease { Name = "scheduler", Owner = Id, UntilUtc = until });
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.ClusterLeases.AnyAsync(x => x.Name == "scheduler", ct)) return false;
            throw;
        }
    }
}
