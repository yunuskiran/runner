using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
namespace Runner.Engine;

/// <summary>
/// One-round-trip, provider-specific commands for jobs without a plugin package. Such jobs have no channel row,
/// so they need no channel lock. Each command performs the same fenced ownership change and journal writes as the
/// EF path in <see cref="JobStore"/>, atomically: SQL Server wraps the batch in an explicit XACT_ABORT transaction,
/// PostgreSQL runs a single statement with data-modifying CTEs (or one implicit-transaction batch for admission).
/// SQLite keeps the EF path. Times are always parameters from the sampled cluster clock, never per-job DB reads.
/// </summary>
public static class PlainJobCommands
{
    public static bool Supported(RunnerDb db) => db.Database.IsSqlServer() || db.Database.IsNpgsql();

    private const string SqlServerClaim = """
        SET NOCOUNT ON; SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        UPDATE [dbo].[Jobs] SET [State]=1,[LeaseToken]=@token,[LeaseUntilUtc]=@until,[ResultJson]=NULL,[Worker]=@worker,[Attempts]=[Attempts]+1
        WHERE [Id]=@id AND [PackageId] IS NULL AND [Resource] IS NULL AND [CancellationRequested]=0 AND [Attempts]<[MaxAttempts]
          AND [Attempts]=@attempts AND [State]=@state AND ([LeaseToken]=@old OR ([LeaseToken] IS NULL AND @old IS NULL))
          AND (([State]=0 AND [AvailableUtc]<=@now) OR ([State]=1 AND [LeaseUntilUtc]<=@now))
          AND (@checkNode=0 OR EXISTS (SELECT 1 FROM [dbo].[WorkerNodes] WHERE [Id]=@worker AND [DrainRequested]=0))
          AND NOT EXISTS (SELECT 1 FROM [dbo].[MaintenanceWindows] WHERE [FromUtc]<=@now AND [ToUtc]>@now);
        IF @@ROWCOUNT=1
        BEGIN
          INSERT INTO [dbo].[Attempts]([Id],[JobId],[JobType],[Attempt],[Worker],[StartedUtc],[FinishedUtc],[Outcome],[DurationMilliseconds],[ErrorCode])
            VALUES(@token,@id,@type,@attempt,@worker,@now,NULL,N'Running',NULL,NULL);
          INSERT INTO [dbo].[JobLogs]([Id],[JobId],[LeaseToken],[TimestampUtc],[Level],[Message])
            VALUES(@logId,@id,@token,@now,N'Information',N'Execution started');
          IF @old IS NOT NULL
            UPDATE [dbo].[Attempts] SET [Outcome]=N'LeaseExpired',[ErrorCode]=N'lease_expired',[FinishedUtc]=@now,
              [DurationMilliseconds]=CASE WHEN [StartedUtc]>@now THEN 0 ELSE DATEDIFF_BIG(microsecond,[StartedUtc],@now)/1000.0 END
            WHERE [Id]=@old AND [Outcome]=N'Running';
          COMMIT TRANSACTION; SELECT 1;
        END
        ELSE BEGIN ROLLBACK TRANSACTION; SELECT 0; END
        """;

    private const string PostgresClaim = """
        WITH claimed AS (
          UPDATE "Jobs" SET "State"=1,"LeaseToken"=@token,"LeaseUntilUtc"=@until,"ResultJson"=NULL,"Worker"=@worker,"Attempts"="Attempts"+1
          WHERE "Id"=@id AND "PackageId" IS NULL AND "Resource" IS NULL AND NOT "CancellationRequested" AND "Attempts"<"MaxAttempts"
            AND "Attempts"=@attempts AND "State"=@state AND "LeaseToken" IS NOT DISTINCT FROM @old
            AND (("State"=0 AND "AvailableUtc"<=@now) OR ("State"=1 AND "LeaseUntilUtc"<=@now))
            AND (NOT @checkNode OR EXISTS (SELECT 1 FROM "WorkerNodes" WHERE "Id"=@worker AND NOT "DrainRequested"))
            AND NOT EXISTS (SELECT 1 FROM "MaintenanceWindows" WHERE "FromUtc"<=@now AND "ToUtc">@now)
          RETURNING "Id"),
        attempt AS (
          INSERT INTO "Attempts"("Id","JobId","JobType","Attempt","Worker","StartedUtc","FinishedUtc","Outcome","DurationMilliseconds","ErrorCode")
          SELECT @token,@id,@type,@attempt,@worker,@now,NULL,'Running',NULL,NULL FROM claimed),
        journal AS (
          INSERT INTO "JobLogs"("Id","JobId","LeaseToken","TimestampUtc","Level","Message")
          SELECT @logId,@id,@token,@now,'Information','Execution started' FROM claimed),
        abandoned AS (
          UPDATE "Attempts" SET "Outcome"='LeaseExpired',"ErrorCode"='lease_expired',"FinishedUtc"=@now,
            "DurationMilliseconds"=GREATEST(0,EXTRACT(EPOCH FROM (@now-"StartedUtc"))*1000)
          WHERE "Id"=@old AND "Outcome"='Running' AND EXISTS (SELECT 1 FROM claimed))
        SELECT COUNT(*)::int FROM claimed
        """;

    /// <summary>Claims one package-free candidate if every snapshot pin and eligibility predicate still holds.</summary>
    public static async Task<bool> ClaimAsync(RunnerDb db, Job candidate, Guid token, string worker, DateTime now, DateTime until,
        bool checkNode, CancellationToken ct)
    {
        if (candidate.PackageId is not null || candidate.Resource is not null) throw new InvalidOperationException("Jobs with a package or a shared resource require the locked path");
        var sqlServer = db.Database.IsSqlServer();
        await using var command = await CreateAsync(db, sqlServer ? SqlServerClaim : PostgresClaim, ct);
        Add(command, "token", token); Add(command, "until", until); Add(command, "worker", worker);
        Add(command, "id", candidate.Id); Add(command, "attempts", candidate.Attempts); Add(command, "state", (int)candidate.State);
        Add(command, "old", candidate.LeaseToken, DbType.Guid); Add(command, "now", now); Add(command, "checkNode", checkNode);
        Add(command, "type", candidate.Type); Add(command, "attempt", candidate.Attempts + 1); Add(command, "logId", Guid.NewGuid());
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
    }

    private const string SqlServerComplete = """
        SET NOCOUNT ON; SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        UPDATE [dbo].[Jobs] SET [State]=@state,[ErrorCode]=@error,[ResultJson]=@result,[AvailableUtc]=@available,
          [FinishedUtc]=@finished,[LeaseToken]=NULL,[LeaseUntilUtc]=NULL
        WHERE [Id]=@id AND [State]=1 AND [LeaseToken]=@token AND [LeaseUntilUtc]>@now AND [CancellationRequested]=0
          AND [PackageId] IS NULL;
        IF @@ROWCOUNT=1
        BEGIN
          UPDATE [dbo].[Attempts] SET [Outcome]=@outcome,[ErrorCode]=@error,[FinishedUtc]=@now,
            [DurationMilliseconds]=CASE WHEN [StartedUtc]>@now THEN 0 ELSE DATEDIFF_BIG(microsecond,[StartedUtc],@now)/1000.0 END
          WHERE [Id]=@token AND [Outcome]=N'Running';
          INSERT INTO [dbo].[JobLogs]([Id],[JobId],[LeaseToken],[TimestampUtc],[Level],[Message])
            VALUES(@logId,@id,@token,@now,@level,@message);
          IF @alert=1
            INSERT INTO [dbo].[Alerts]([Id],[JobId],[JobType],[ErrorCode],[CreatedUtc],[Acknowledged],[Routed],[DeliveryState],[DeliveryAttempts],[NextDeliveryUtc],[DeliveryToken],[DeliveryLeaseUtc])
              VALUES(@token,@id,@type,@alertError,@now,0,0,N'Pending',0,@now,NULL,NULL);
          COMMIT TRANSACTION; SELECT 1;
        END
        ELSE BEGIN ROLLBACK TRANSACTION; SELECT 0; END
        """;

    private const string PostgresComplete = """
        WITH completed AS (
          UPDATE "Jobs" SET "State"=@state,"ErrorCode"=@error,"ResultJson"=@result,"AvailableUtc"=@available,
            "FinishedUtc"=@finished,"LeaseToken"=NULL,"LeaseUntilUtc"=NULL
          WHERE "Id"=@id AND "State"=1 AND "LeaseToken"=@token AND "LeaseUntilUtc">@now AND NOT "CancellationRequested"
            AND "PackageId" IS NULL
          RETURNING "Id"),
        attempt AS (
          UPDATE "Attempts" SET "Outcome"=@outcome,"ErrorCode"=@error,"FinishedUtc"=@now,
            "DurationMilliseconds"=GREATEST(0,EXTRACT(EPOCH FROM (@now-"StartedUtc"))*1000)
          WHERE "Id"=@token AND "Outcome"='Running' AND EXISTS (SELECT 1 FROM completed)),
        journal AS (
          INSERT INTO "JobLogs"("Id","JobId","LeaseToken","TimestampUtc","Level","Message")
          SELECT @logId,@id,@token,@now,@level,@message FROM completed),
        alert AS (
          INSERT INTO "Alerts"("Id","JobId","JobType","ErrorCode","CreatedUtc","Acknowledged","Routed","DeliveryState","DeliveryAttempts","NextDeliveryUtc","DeliveryToken","DeliveryLeaseUtc")
          SELECT @token,@id,@type,@alertError,@now,FALSE,FALSE,'Pending',0,@now,NULL,NULL FROM completed WHERE @alert)
        SELECT COUNT(*)::int FROM completed
        """;

    /// <summary>Fenced completion plus attempt, lifecycle log and terminal alert in one atomic round trip.</summary>
    public static async Task<bool> CompleteAsync(RunnerDb db, Job job, JobState state, string? error, string? result, DateTime now,
        DateTime available, string outcome, string level, string message, bool alert, CancellationToken ct)
    {
        if (job.PackageId is not null) throw new InvalidOperationException("Package jobs require the channel-locked path");
        var sqlServer = db.Database.IsSqlServer();
        await using var command = await CreateAsync(db, sqlServer ? SqlServerComplete : PostgresComplete, ct);
        Add(command, "state", (int)state); Add(command, "error", error, DbType.String); Add(command, "result", result, DbType.String);
        Add(command, "available", available); Add(command, "finished", state == JobState.Pending ? null : now, DbType.DateTime2);
        Add(command, "id", job.Id); Add(command, "token", job.LeaseToken!.Value); Add(command, "now", now);
        Add(command, "outcome", outcome); Add(command, "logId", Guid.NewGuid()); Add(command, "level", level); Add(command, "message", message);
        Add(command, "alert", alert); Add(command, "type", job.Type); Add(command, "alertError", error ?? "handler_failed");
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
    }

    private const string JobColumns = "\"Id\",\"WorkflowId\",\"StepKey\",\"Queue\",\"Priority\",\"PriorityUtc\",\"PackageId\",\"PackageVersion\",\"Type\",\"Payload\",\"IdempotencyKey\",\"State\",\"Attempts\",\"MaxAttempts\",\"CreatedUtc\",\"AvailableUtc\",\"FinishedUtc\",\"LeaseUntilUtc\",\"LeaseToken\",\"Worker\",\"CancellationRequested\",\"ErrorCode\",\"ResultJson\",\"WakeRequested\",\"Resource\"";
    private const string SqlServerJobColumns = "[Id],[WorkflowId],[StepKey],[Queue],[Priority],[PriorityUtc],[PackageId],[PackageVersion],[Type],[Payload],[IdempotencyKey],[State],[Attempts],[MaxAttempts],[CreatedUtc],[AvailableUtc],[FinishedUtc],[LeaseUntilUtc],[LeaseToken],[Worker],[CancellationRequested],[ErrorCode],[ResultJson],[WakeRequested],[Resource]";
    private const string JobValues = "@id,@workflowId,@stepKey,@queue,@priority,@priorityUtc,@packageId,@packageVersion,@type,@payload,@key,@state,@attempts,@maxAttempts,@created,@available,NULL,NULL,NULL,NULL,@cancel,NULL,NULL,@wake,@resource";

    private static readonly string SqlServerEnqueue = $"""
        SET NOCOUNT ON; SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        UPDATE [dbo].[ClusterLeases] SET [UntilUtc]=[UntilUtc] WHERE [Name]=N'admission';
        IF (SELECT COUNT(*) FROM [dbo].[Jobs] WHERE [State] IN (0,1,5)) <= @limit
        BEGIN
          INSERT INTO [dbo].[Jobs]({SqlServerJobColumns}) VALUES({JobValues});
          COMMIT TRANSACTION; SELECT 1;
        END
        ELSE BEGIN ROLLBACK TRANSACTION; SELECT 0; END
        """;

    /// <summary>
    /// Admission-locked enqueue of one job without an idempotency key in one round trip. Returns false when the
    /// outstanding-job limit would be exceeded. PostgreSQL uses a two-statement implicit-transaction batch so the
    /// capacity count takes its snapshot after the admission row lock is held.
    /// </summary>
    public static async Task<bool> EnqueueAsync(RunnerDb db, Job job, int limit, CancellationToken ct)
    {
        if (job.IdempotencyKey is not null) throw new InvalidOperationException("Idempotent submissions use the EF path");
        var close = db.Database.GetDbConnection().State != ConnectionState.Open;
        if (close) await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (db.Database.IsSqlServer())
            {
                await using var command = await CreateAsync(db, SqlServerEnqueue, ct);
                AddJob(command, job, limit);
                return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
            }
            await using var batch = new NpgsqlBatch((NpgsqlConnection)db.Database.GetDbConnection());
            batch.BatchCommands.Add(new NpgsqlBatchCommand("""UPDATE "ClusterLeases" SET "UntilUtc"="UntilUtc" WHERE "Name"='admission'"""));
            var insert = new NpgsqlBatchCommand($"""
                INSERT INTO "Jobs"({JobColumns}) SELECT {JobValues}
                WHERE (SELECT COUNT(*) FROM "Jobs" WHERE "State" IN (0,1,5)) <= @limit
                """);
            batch.BatchCommands.Add(insert);
            using var holder = new NpgsqlCommand();
            AddJob(holder, job, limit);
            foreach (NpgsqlParameter parameter in holder.Parameters) insert.Parameters.Add(parameter.Clone());
            await batch.ExecuteNonQueryAsync(ct);
            return insert.RecordsAffected == 1;
        }
        finally { if (close) await db.Database.CloseConnectionAsync(); }
    }

    private static void AddJob(DbCommand command, Job job, int limit)
    {
        Add(command, "id", job.Id); Add(command, "workflowId", job.WorkflowId, DbType.Guid); Add(command, "stepKey", job.StepKey, DbType.String);
        Add(command, "queue", job.Queue); Add(command, "priority", job.Priority); Add(command, "priorityUtc", job.PriorityUtc);
        Add(command, "packageId", job.PackageId, DbType.String); Add(command, "packageVersion", job.PackageVersion, DbType.String);
        Add(command, "type", job.Type); Add(command, "payload", job.Payload); Add(command, "key", job.IdempotencyKey, DbType.String);
        Add(command, "state", (int)job.State); Add(command, "attempts", job.Attempts); Add(command, "maxAttempts", job.MaxAttempts);
        Add(command, "created", job.CreatedUtc); Add(command, "available", job.AvailableUtc); Add(command, "cancel", job.CancellationRequested); Add(command, "wake", job.WakeRequested); Add(command, "resource", job.Resource, DbType.String);
        Add(command, "limit", limit - 1);
    }

    private static async Task<DbCommand> CreateAsync(RunnerDb db, string sql, CancellationToken ct)
    {
        if (db.Database.GetDbConnection().State != ConnectionState.Open) await db.Database.OpenConnectionAsync(ct);
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        if (db.Database.CurrentTransaction?.GetDbTransaction() is { } transaction) command.Transaction = transaction;
        return command;
    }

    private static void Add(DbCommand command, string name, object? value, DbType? nullType = null)
    {
        var type = nullType ?? value switch
        {
            Guid => DbType.Guid, DateTime => DbType.DateTime2, int => DbType.Int32, bool => DbType.Boolean, string => DbType.String,
            _ => throw new ArgumentException("Unsupported parameter type", name)
        };
        if (value is DateTime time && time.Kind != DateTimeKind.Utc) value = DateTime.SpecifyKind(time, DateTimeKind.Utc);
        DbParameter parameter = command switch
        {
            SqlCommand => new SqlParameter(name, type switch
            {
                DbType.Guid => SqlDbType.UniqueIdentifier, DbType.DateTime2 => SqlDbType.DateTime2, DbType.Int32 => SqlDbType.Int,
                DbType.Boolean => SqlDbType.Bit, _ => SqlDbType.NVarChar
            }) { Size = type == DbType.String ? -1 : 0 },
            NpgsqlCommand => new NpgsqlParameter(name, type switch
            {
                DbType.Guid => NpgsqlDbType.Uuid, DbType.DateTime2 => NpgsqlDbType.TimestampTz, DbType.Int32 => NpgsqlDbType.Integer,
                DbType.Boolean => NpgsqlDbType.Boolean, _ => NpgsqlDbType.Text
            }),
            _ => throw new InvalidOperationException("Unsupported provider")
        };
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
