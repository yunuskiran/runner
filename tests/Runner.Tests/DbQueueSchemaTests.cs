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
}
