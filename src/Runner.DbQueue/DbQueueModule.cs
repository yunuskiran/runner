using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Runner.Engine;
namespace Runner.DbQueue;

/// <summary>DbQueue: a Service Bus–style queue in the Runner database, fed through a transactional outbox.</summary>
public sealed class DbQueueModule : IRunnerModule
{
    public const int SchemaVersion = 11;
    public string Name => "dbqueue";
    public string Title => "Queues";
    public IReadOnlyList<string> AdminWritePrefixes => ["/api/queues"];
    public void MapEndpoints(Microsoft.AspNetCore.Routing.RouteGroupBuilder api) => api.MapDbQueue();
    public ModuleDashboard Dashboard => new(typeof(DbQueueModule).Assembly, "Runner.DbQueue.queues.js");

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<DbQueueWork>();
        services.AddSingleton<DbQueueStore>();
        services.AddSingleton<DbQueueReceiver>();
        services.AddSingleton<DbQueueSessions>();
        services.AddSingleton<DbQueueRelay>();
        services.AddSingleton(sp => new DbQueueMetrics(sp.GetRequiredService<IDbContextFactory<RunnerDb>>(), () => DateTime.UtcNow));
        services.AddHostedService(sp => sp.GetRequiredService<DbQueueMetrics>());
        services.AddSingleton<IJobCompletionParticipant, DbQueueParticipant>();
        services.AddSingleton(sp => DbQueueHostOperations.Create(
            sp.GetRequiredService<DbQueueStore>(), sp.GetRequiredService<DbQueueReceiver>(), sp.GetRequiredService<DbQueueSessions>()));
        foreach (var name in DbQueueHostOperations.Names)
            services.AddSingleton<IHostOperation>(sp => sp.GetRequiredService<IReadOnlyList<IHostOperation>>().Single(x => x.Name == name));
        services.AddSingleton<DbQueueAdmin>();
        services.AddHostedService<DbQueueBackground>();
    }

    public void ConfigureModel(ModelBuilder builder)
    {
        var queue = builder.Entity<DbQueueEntity>();
        queue.ToTable("DbQueues"); queue.HasKey(x => x.Name);
        queue.Property(x => x.Name).HasMaxLength(120); queue.Property(x => x.Kind).HasMaxLength(16);

        var subscription = builder.Entity<DbQueueSubscription>();
        subscription.ToTable("DbQueueSubscriptions");
        subscription.HasIndex(x => new { x.QueueName, x.Name }).IsUnique();
        subscription.Property(x => x.QueueName).HasMaxLength(120); subscription.Property(x => x.Name).HasMaxLength(120);
        subscription.Property(x => x.TargetKind).HasMaxLength(16); subscription.Property(x => x.JobType).HasMaxLength(200);
        subscription.Property(x => x.PackageId).HasMaxLength(200); subscription.Property(x => x.FlowName).HasMaxLength(120);

        var message = builder.Entity<DbQueueMessage>();
        message.ToTable("DbQueueMessages"); message.HasKey(x => x.SequenceNumber);
        message.Property(x => x.SequenceNumber).ValueGeneratedOnAdd();
        message.HasIndex(x => x.Id).IsUnique();
        message.HasIndex(x => new { x.QueueName, x.SubscriptionId, x.State, x.VisibleUtc });
        message.HasIndex(x => x.SourceJobId); message.HasIndex(x => x.LockOwnerJobId);
        // Relay (copies per subscription in order), maintenance (by state and expiry) and session receive/accept.
        message.HasIndex(x => new { x.SubscriptionId, x.State, x.SequenceNumber });
        message.HasIndex(x => new { x.State, x.ExpiresUtc });
        message.HasIndex(x => new { x.QueueName, x.SessionId, x.SequenceNumber });
        message.Property(x => x.QueueName).HasMaxLength(120); message.Property(x => x.MessageId).HasMaxLength(128);
        message.Property(x => x.CorrelationId).HasMaxLength(128); message.Property(x => x.SessionId).HasMaxLength(128);
        message.Property(x => x.State).HasMaxLength(16); message.Property(x => x.DeadLetterReason).HasMaxLength(256);
        message.Property(x => x.SettleAction).HasMaxLength(16); message.Property(x => x.SettleReason).HasMaxLength(256);

        var session = builder.Entity<DbQueueSessionRow>();
        session.ToTable("DbQueueSessions"); session.HasKey(x => new { x.QueueName, x.SubscriptionId, x.SessionId });
        session.Property(x => x.QueueName).HasMaxLength(120); session.Property(x => x.SubscriptionId).HasMaxLength(32);
        session.Property(x => x.SessionId).HasMaxLength(128);
        session.HasIndex(x => x.LockOwnerJobId); session.HasIndex(x => x.InFlightJobId);

        var duplicate = builder.Entity<DbQueueDuplicate>();
        duplicate.ToTable("DbQueueDuplicates"); duplicate.HasKey(x => new { x.QueueName, x.MessageId });
        duplicate.HasIndex(x => x.ExpiresUtc);
        duplicate.Property(x => x.QueueName).HasMaxLength(120); duplicate.Property(x => x.MessageId).HasMaxLength(128);
    }

    public IReadOnlyList<ModuleUpgrade> Upgrades { get; } =
    [
        new(SchemaVersion, "DbQueues", typeof(DbQueueModule).Assembly, "Runner.DbQueue.Migrations.011-dbqueue", async (db, ct) =>
        {
            await SchemaProbe.Ordered<DbQueueEntity>(db).Take(1).ToListAsync(ct);
            await SchemaProbe.Ordered<DbQueueSubscription>(db).Take(1).ToListAsync(ct);
            await SchemaProbe.Ordered<DbQueueMessage>(db).Take(1).ToListAsync(ct);
            await SchemaProbe.Ordered<DbQueueSessionRow>(db).Take(1).ToListAsync(ct);
            await SchemaProbe.Ordered<DbQueueDuplicate>(db).Take(1).ToListAsync(ct);
        })
    ];
}
