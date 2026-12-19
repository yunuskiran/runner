using Microsoft.EntityFrameworkCore;
using Runner.DbQueue;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    [Fact] public async Task DbQueue_upgrade_creates_tables_and_is_repeatable()
    {
        var original = await Add();
        await using var db = factory.CreateDbContext();
        db.Set<Runner.Flows.FlowRecord>().Add(new Runner.Flows.FlowRecord { Name = "keep", Version = 1, DefinitionJson = "{}", DefinitionHash = "h" });
        db.Set<DbQueueEntity>().Add(new DbQueueEntity { Name = "orders", Kind = DbQueueKinds.Queue });
        await db.SaveChangesAsync();
        // Drop the module tables, as on a database created before version 11, then upgrade twice.
        var drop = string.Join("; ", new[] { "DbQueueDuplicates", "DbQueueSessions", "DbQueueMessages", "DbQueueSubscriptions", "DbQueues" }
            .Select(t => db.Database.IsSqlServer() ? $"DROP TABLE [dbo].[{t}]" : $"DROP TABLE \"{t}\""));
        await db.Database.ExecuteSqlRawAsync(drop);
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal(original.Id, (await db.Jobs.SingleAsync()).Id);
        Assert.Equal("keep", (await db.Set<Runner.Flows.FlowRecord>().SingleAsync()).Name);
        db.ChangeTracker.Clear();
        var queue = new DbQueueEntity { Name = "orders", Kind = DbQueueKinds.Topic, RequiresSession = true };
        var subscription = new DbQueueSubscription { QueueName = "orders", Name = "audit", TargetKind = "job", JobType = "echo" };
        db.AddRange(queue, subscription,
            new DbQueueMessage { QueueName = "orders", MessageId = "m1", Body = "{}", SessionId = "s1", State = DbQueueStates.Ready },
            new DbQueueMessage { QueueName = "orders", MessageId = "m2", Body = "{}", SessionId = "s1", State = DbQueueStates.Ready },
            new DbQueueSessionRow { QueueName = "orders", SubscriptionId = "", SessionId = "s1" },
            new DbQueueDuplicate { QueueName = "orders", MessageId = "m1", ExpiresUtc = now });
        await db.SaveChangesAsync();
        var messages = await db.Set<DbQueueMessage>().OrderBy(x => x.SequenceNumber).ToListAsync();
        Assert.Equal(["m1", "m2"], messages.Select(x => x.MessageId));
        Assert.True(messages[1].SequenceNumber > messages[0].SequenceNumber);
        Assert.Equal(DbQueueKinds.Topic, (await db.Set<DbQueueEntity>().SingleAsync()).Kind);
        db.Add(new DbQueueSubscription { QueueName = "orders", Name = "audit", TargetKind = "job", JobType = "echo" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync()); // Unique (QueueName, Name) survives the upgrade.
    }

    private static readonly string[] HotPathIndexes =
    [
        "IX_DbQueueMessages_SubscriptionId_State_SequenceNumber", "IX_DbQueueMessages_State_ExpiresUtc",
        "IX_DbQueueMessages_QueueName_SessionId_SequenceNumber", "IX_DbQueueSessions_LockOwnerJobId", "IX_DbQueueSessions_InFlightJobId"
    ];

    private static async Task<List<string>> IndexNames(RunnerDb db)
    {
        var sql = db.Database.IsNpgsql() ? "SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = current_schema()"
            : db.Database.IsSqlServer() ? "SELECT name AS [Value] FROM sys.indexes WHERE name IS NOT NULL"
            : "SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'index'";
        return await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
    }

    [Fact] public async Task DbQueue_hot_path_indexes_exist_when_created_and_after_upgrade()
    {
        await using var db = factory.CreateDbContext();
        Assert.Subset((await IndexNames(db)).ToHashSet(), HotPathIndexes.ToHashSet());
        var drop = string.Join("; ", new[] { "DbQueueDuplicates", "DbQueueSessions", "DbQueueMessages", "DbQueueSubscriptions", "DbQueues" }
            .Select(t => db.Database.IsSqlServer() ? $"DROP TABLE [dbo].[{t}]" : $"DROP TABLE \"{t}\""));
        await db.Database.ExecuteSqlRawAsync(drop);
        await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Subset((await IndexNames(db)).ToHashSet(), HotPathIndexes.ToHashSet());
    }

    [Fact] public async Task Dbqueue_queries_do_not_log_unordered_row_limit_warnings()
    {
        // Any unordered Skip/Take in the module probe, maintenance or relay throws instead of logging a warning.
        var strict = new TestFactory(new DbContextOptionsBuilder<RunnerDb>(dbOptions)
            .ConfigureWarnings(w => w.Throw(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.RowLimitingOperationWithoutOrderByWarning)).Options);
        await using (var db = strict.CreateDbContext()) await SchemaUpgrade.ApplyAllAsync(db);
        var work = new DbQueueWork();
        await new DbQueueStore(strict, work).MaintainAsync(now, default);
        var relay = new DbQueueRelay(strict, work, []);
        await relay.FanOutAsync(now, default); await relay.DeliverAsync(now, default);
    }
}
