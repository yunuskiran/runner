using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>Explicit, single-operator upgrade from the initial schema. Run with workers stopped.</summary>
public static class SchemaUpgrade
{
    public static async Task ApplyFunctionsAsync(RunnerDb db, CancellationToken ct = default)
    {
        var pg = db.Database.IsNpgsql();
        var mssql = db.Database.IsSqlServer();
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(mssql
            ? "IF OBJECT_ID(N'dbo.__RunnerSchema', N'U') IS NULL CREATE TABLE [dbo].[__RunnerSchema] ([Version] int NOT NULL PRIMARY KEY)"
            : "CREATE TABLE IF NOT EXISTS \"__RunnerSchema\" (\"Version\" integer NOT NULL PRIMARY KEY)", ct);
        var hasResult = false;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = mssql
                ? "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Jobs') AND name = N'ResultJson'"
                : pg
                ? "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'Jobs' AND column_name = 'ResultJson'"
                : "SELECT name FROM pragma_table_info('Jobs') WHERE name = 'ResultJson'";
            hasResult = await command.ExecuteScalarAsync(ct) is not null;
        }
        if (!hasResult)
        {
            var suffix = mssql ? "mssql" : pg ? "postgres" : "sqlite";
            var resource = $"Runner.Engine.Migrations.002-functions.{suffix}.sql";
            await using var stream = typeof(SchemaUpgrade).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException("Upgrade resource missing");
            using var reader = new StreamReader(stream);
            await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
        }
        // Verify the full new shape before recording success, including on freshly initialized databases.
        // The Functions table is owned by the scripting module (version 10), which verifies it; core verifies its own column.
        await db.Jobs.AsNoTracking().OrderBy(x => x.Id).Select(x => x.ResultJson).Take(1).ToListAsync(ct);
        await RecordVersionAsync(db, 2, ct);
        await transaction.CommitAsync(ct);
    }
    public static async Task ApplyOperationsAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyFunctionsAsync(db, ct);
        var pg = db.Database.IsNpgsql();
        var mssql = db.Database.IsSqlServer();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = mssql
            ? "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo') AND name = N'Attempts'"
            : pg
            ? "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'Attempts'"
            : "SELECT name FROM sqlite_master WHERE type='table' AND name='Attempts'";
        if (await command.ExecuteScalarAsync(ct) is null)
        {
            var resource = $"Runner.Engine.Migrations.003-operations.{(mssql ? "mssql" : pg ? "postgres" : "sqlite")}.sql";
            await using var stream = typeof(SchemaUpgrade).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException("Upgrade resource missing");
            using var reader = new StreamReader(stream);
            await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
        }
        await db.Attempts.AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
        await db.JobLogs.AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
        // Later versions add columns, so earlier versions verify only the shape they created.
        await db.Alerts.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.JobId, x.JobType, x.ErrorCode, x.CreatedUtc, x.Acknowledged, x.DeliveryState, x.DeliveryAttempts, x.NextDeliveryUtc, x.DeliveryToken, x.DeliveryLeaseUtc }).Take(1).ToListAsync(ct);
        await RecordVersionAsync(db, 3, ct);
        await transaction.CommitAsync(ct);
    }

    public static async Task ApplyPackagesAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyOperationsAsync(db, ct);
        var pg = db.Database.IsNpgsql();
        var mssql = db.Database.IsSqlServer();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = mssql
            ? "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo') AND name = N'PluginPackages'"
            : pg
            ? "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'PluginPackages'"
            : "SELECT name FROM sqlite_master WHERE type='table' AND name='PluginPackages'";
        if (await command.ExecuteScalarAsync(ct) is null)
        {
            var resource = $"Runner.Engine.Migrations.004-packages.{(mssql ? "mssql" : pg ? "postgres" : "sqlite")}.sql";
            await using var stream = typeof(SchemaUpgrade).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException("Upgrade resource missing");
            using var reader = new StreamReader(stream);
            await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
        }
        await db.PluginPackages.AsNoTracking().Select(x => x.PackageId).OrderBy(x => x).Take(1).ToListAsync(ct);
        await db.PackageChanges.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.PackageId, x.Version, x.PreviousVersion, x.Enabled, x.Revision, x.TimestampUtc, x.Actor }).Take(1).ToListAsync(ct);
        await db.PluginChannels.AsNoTracking().OrderBy(x => x.PackageId).Select(x => new { x.PackageId, x.ActiveVersion, x.Enabled, x.Revision, x.ChangedUtc }).Take(1).ToListAsync(ct);
        await db.Jobs.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.PackageId, x.PackageVersion }).Take(1).ToListAsync(ct);
        await db.Schedules.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.PackageId, x.PackageVersion }).Take(1).ToListAsync(ct);
        await RecordVersionAsync(db, 4, ct);
        await transaction.CommitAsync(ct);
    }


    public static async Task ApplyConcurrencyAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyPackagesAsync(db, ct);
        var mssql = db.Database.IsSqlServer(); var pg = db.Database.IsNpgsql();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = mssql
            ? "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.PluginChannels') AND name = N'ExecutionMode'"
            : pg ? "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'PluginChannels' AND column_name = 'ExecutionMode'"
            : "SELECT name FROM pragma_table_info('PluginChannels') WHERE name = 'ExecutionMode'";
        if (await command.ExecuteScalarAsync(ct) is null)
        {
            var provider = mssql ? "mssql" : pg ? "postgres" : "sqlite";
            await using var stream = typeof(SchemaUpgrade).Assembly.GetManifestResourceStream($"Runner.Engine.Migrations.005-concurrency.{provider}.sql")
                ?? throw new InvalidOperationException("Upgrade resource missing");
            using var reader = new StreamReader(stream);
            await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
        }
        await db.PluginChannels.AsNoTracking().OrderBy(x => x.PackageId).Select(x => new { x.PackageId, x.ExecutionMode, x.ExecutionToken, x.ExecutionLeaseUtc }).Take(1).ToListAsync(ct);
        await db.PluginPackages.AsNoTracking().OrderBy(x => x.PackageId).Select(x => x.DefaultExecutionMode).Take(1).ToListAsync(ct);
        await db.PackageChanges.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.ExecutionMode, x.PreviousExecutionMode }).Take(1).ToListAsync(ct);
        await RecordVersionAsync(db, 5, ct); await transaction.CommitAsync(ct);
    }

    public static async Task ApplyPlatformAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyConcurrencyAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandText = db.Database.IsSqlServer()
            ? "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo') AND name = N'WorkerNodes'"
            : db.Database.IsNpgsql() ? "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'WorkerNodes'"
            : "SELECT name FROM sqlite_master WHERE type='table' AND name='WorkerNodes'";
        if (await command.ExecuteScalarAsync(ct) is null)
        {
            var provider = db.Database.IsSqlServer() ? "mssql" : db.Database.IsNpgsql() ? "postgres" : "sqlite";
            await using var stream = typeof(SchemaUpgrade).Assembly.GetManifestResourceStream($"Runner.Engine.Migrations.006-platform.{provider}.sql")
                ?? throw new InvalidOperationException("Upgrade resource missing");
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct);
            foreach (var batch in sql.Split("\nGO", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            { command.CommandText = batch; await command.ExecuteNonQueryAsync(ct); }
        }
        await db.WorkerNodes.Probe(db).Take(1).ToListAsync(ct);
        await db.Jobs.AsNoTracking().OrderBy(x => x.Id).Select(x => new { x.Id, x.WorkflowId, x.StepKey, x.Queue, x.Priority, x.PriorityUtc }).Take(1).ToListAsync(ct);
        await db.PluginPackages.Probe(db).Select(x => x.ManifestJson).Take(1).ToListAsync(ct);
        await db.PluginChannels.Probe(db).Select(x => x.MaxConcurrency).Take(1).ToListAsync(ct);
        await db.JobDependencies.Probe(db).Take(1).ToListAsync(ct);
        await db.Workflows.Probe(db).Take(1).ToListAsync(ct);
        await db.AuditRecords.Probe(db).Take(1).ToListAsync(ct);
        await db.Schedules.Probe(db).Select(x => new { x.Id, x.Type, x.Payload, x.IntervalSeconds, x.NextUtc, x.Enabled, x.Cron, x.TimeZoneId, x.MisfirePolicy, x.PackageId, x.PackageVersion }).Take(1).ToListAsync(ct);
        await RecordVersionAsync(db, 6, ct); await tx.CommitAsync(ct);
    }

    /// <summary>Version 7: durable job checkpoints used by flows and other long-running modules.</summary>
    public static async Task ApplyCheckpointsAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyPlatformAsync(db, ct);
        await ApplyVersionAsync(db, new ModuleUpgrade(7, "Checkpoints", typeof(SchemaUpgrade).Assembly, "Runner.Engine.Migrations.007-checkpoints",
            async (d, token) => await d.Checkpoints.AsNoTracking().OrderBy(x => x.JobId).Take(1).ToListAsync(token)), ct);
    }

    /// <summary>Version 13: schedule names, revisions, deadlines and run history, and the wake flag of suspended jobs. The version ledger is shared with modules (8–12).</summary>
    public const int ScheduleOperationsVersion = 13;
    private static readonly ModuleUpgrade ScheduleOperations = new(ScheduleOperationsVersion, "ScheduleRuns", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.013-schedule-operations", async (db, ct) =>
        {
            await db.ScheduleRuns.Probe(db).Select(x => new { x.ScheduleId, x.DueUtc, x.JobId, x.Manual, x.CheckUtc, x.Missed }).Take(1).ToListAsync(ct);
            // Only this version's columns: later versions add more to the same table.
            await db.Schedules.Probe(db).Select(x => new { x.Name, x.DeadlineSeconds, x.Revision }).Take(1).ToListAsync(ct);
            await db.Alerts.Probe(db).Select(x => x.ScheduleId).Take(1).ToListAsync(ct);
            await db.Jobs.Probe(db).Select(x => new { x.Id, x.Queue, x.Priority, x.PriorityUtc, x.WorkflowId, x.StepKey, x.PackageId, x.IdempotencyKey, x.WakeRequested }).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 14: applications set up in the dashboard and the attempt limit of schedules.</summary>
    public const int ApplicationsVersion = 14;
    private static readonly ModuleUpgrade Applications = new(ApplicationsVersion, "Applications", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.014-applications", async (db, ct) =>
        {
            await db.Applications.Probe(db).Take(1).ToListAsync(ct);
            await db.Schedules.Probe(db).Select(x => x.MaxAttempts).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 15: measurements of watched schedules.</summary>
    public const int UsualRunsVersion = 15;
    private static readonly ModuleUpgrade UsualRunsUpgrade = new(UsualRunsVersion, "RunMeasurements", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.015-usual-runs", async (db, ct) =>
        {
            await db.RunMeasurements.Probe(db).Take(1).ToListAsync(ct);
            await db.Schedules.Probe(db).Select(x => x.WatchUnusual).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 16: overlap policy, calendar rules and holidays of schedules, stored connections and alert recipients.</summary>
    public const int OperatorSetupVersion = 16;
    private static readonly ModuleUpgrade OperatorSetup = new(OperatorSetupVersion, "AlertRoutes", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.016-operator-setup", async (db, ct) =>
        {
            await db.Schedules.Probe(db).Select(x => new { x.OverlapPolicy, x.LastJobId, x.Rule, x.HolidayCalendar }).Take(1).ToListAsync(ct);
            await db.ScheduleRuns.Probe(db).Select(x => new { x.Overlapped, x.JobId }).Take(1).ToListAsync(ct);
            await db.Alerts.Probe(db).Select(x => new { x.Routed, x.CreatedUtc }).Take(1).ToListAsync(ct);
            await db.HolidayCalendars.Probe(db).Take(1).ToListAsync(ct);
            await db.Connections.Probe(db).Take(1).ToListAsync(ct);
            await db.AlertRoutes.Probe(db).Select(x => new { x.Name, x.DefinitionJson, x.SecretCipher, x.Enabled, x.CreatedUtc, x.Revision }).Take(1).ToListAsync(ct);
            await db.AlertDeliveries.Probe(db).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 17: days of a schedule that run again, and what changed since the last successful run.</summary>
    public const int RunDaysVersion = 17;
    private static readonly ModuleUpgrade RunDays = new(RunDaysVersion, "RunBaselines", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.017-run-days", async (db, ct) =>
        {
            await db.ScheduleRuns.Probe(db).Select(x => new { x.Day, x.Waiting }).Take(1).ToListAsync(ct);
            await db.RunBaselines.Probe(db).Take(1).ToListAsync(ct);
            await db.RunDifferences.Probe(db).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 18: follow-up schedules, files that start a schedule, maintenance windows and daily summaries.</summary>
    public const int AutomationVersion = 18;
    private static readonly ModuleUpgrade Automation = new(AutomationVersion, "FileTriggers", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.018-automation", async (db, ct) =>
        {
            await db.Schedules.Probe(db).Select(x => new { x.OnSuccessId, x.OnFailureId }).Take(1).ToListAsync(ct);
            await db.ScheduleRuns.Probe(db).Select(x => new { x.Cause, x.CauseId, x.InputFile, x.Follow }).Take(1).ToListAsync(ct);
            await db.AlertRoutes.Probe(db).Take(1).ToListAsync(ct);
            await db.MaintenanceWindows.Probe(db).Take(1).ToListAsync(ct);
            await db.FileTriggers.Probe(db).Select(x => new { x.ScheduleId, x.Folder, x.Pattern, x.SettleSeconds, x.IncludeExisting, x.Enabled, x.Ready, x.Revision, x.LastFileUtc, x.Problem }).Take(1).ToListAsync(ct);
            await db.FileArrivals.Probe(db).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 19: schedules that must be ready by a time, files that arrive together, and details of alerts.</summary>
    public const int ForesightVersion = 19;
    private static readonly ModuleUpgrade Foresight = new(ForesightVersion, "ScheduleForecasts", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.019-foresight", async (db, ct) =>
        {
            await db.Schedules.Probe(db).Select(x => x.ReadyBy).Take(1).ToListAsync(ct);
            await db.ScheduleRuns.Probe(db).Take(1).ToListAsync(ct);
            await db.Alerts.Probe(db).Take(1).ToListAsync(ct);
            await db.FileTriggers.Probe(db).Take(1).ToListAsync(ct);
            await db.ScheduleForecasts.Probe(db).Take(1).ToListAsync(ct);
        });

    /// <summary>Version 20: jobs that must not run at the same time, and what helped against earlier failures.</summary>
    public const int FailuresVersion = 20;
    private static readonly ModuleUpgrade Failures = new(FailuresVersion, "ScheduleFailures", typeof(SchemaUpgrade).Assembly,
        "Runner.Engine.Migrations.020-failures", async (db, ct) =>
        {
            await db.Jobs.Probe(db).Take(1).ToListAsync(ct);
            await db.Schedules.Probe(db).Take(1).ToListAsync(ct);
            await db.SharedResources.Probe(db).Take(1).ToListAsync(ct);
            await db.ScheduleFailures.Probe(db).Take(1).ToListAsync(ct);
        });

    /// <summary>Core versions 2–7 and 13–20 together with every registered module upgrade, in version order. Repeatable.</summary>
    public static async Task ApplyAllAsync(RunnerDb db, CancellationToken ct = default)
    {
        await ApplyCheckpointsAsync(db, ct);
        var upgrades = RunnerModules.All.SelectMany(x => x.Upgrades).Append(ScheduleOperations).Append(Applications).Append(UsualRunsUpgrade).Append(OperatorSetup).Append(RunDays).Append(Automation).Append(Foresight).Append(Failures).OrderBy(x => x.Version).ToList();
        if (upgrades.Select(x => x.Version).Distinct().Count() != upgrades.Count || upgrades.Any(x => x.Version <= 7))
            throw new InvalidOperationException("Module schema versions must be unique, greater than 7 and not a core version");
        foreach (var upgrade in upgrades) await ApplyVersionAsync(db, upgrade, ct);
    }

    public static async Task ApplyVersionAsync(RunnerDb db, ModuleUpgrade upgrade, CancellationToken ct)
    {
        var mssql = db.Database.IsSqlServer(); var pg = db.Database.IsNpgsql();
        await db.Database.OpenConnectionAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        var probe = command.CreateParameter(); probe.ParameterName = mssql ? "@table" : pg ? "@table" : "$table"; probe.Value = upgrade.ProbeTable;
        command.Parameters.Add(probe);
        command.CommandText = mssql
            ? "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo') AND name = @table"
            : pg ? "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = @table"
            : "SELECT name FROM sqlite_master WHERE type='table' AND name = $table";
        if (await command.ExecuteScalarAsync(ct) is null)
        {
            command.Parameters.Clear();
            var provider = mssql ? "mssql" : pg ? "postgres" : "sqlite";
            await using var stream = upgrade.ResourceAssembly.GetManifestResourceStream($"{upgrade.ResourcePrefix}.{provider}.sql")
                ?? throw new InvalidOperationException("Upgrade resource missing: " + upgrade.ResourcePrefix);
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(ct);
            foreach (var batch in mssql ? sql.Split("\nGO", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [sql])
            { command.CommandText = batch; await command.ExecuteNonQueryAsync(ct); }
        }
        await upgrade.VerifyAsync(db, ct);
        await RecordVersionAsync(db, upgrade.Version, ct);
        await tx.CommitAsync(ct);
    }

    private static Task<int> RecordVersionAsync(RunnerDb db, int version, CancellationToken ct) => db.Database.IsSqlServer()
        ? db.Database.ExecuteSqlAsync($"IF NOT EXISTS (SELECT 1 FROM [dbo].[__RunnerSchema] WITH (UPDLOCK, HOLDLOCK) WHERE [Version] = {version}) INSERT INTO [dbo].[__RunnerSchema] ([Version]) VALUES ({version})", ct)
        : db.Database.ExecuteSqlAsync($"INSERT INTO \"__RunnerSchema\" (\"Version\") VALUES ({version}) ON CONFLICT (\"Version\") DO NOTHING", ct);

}
