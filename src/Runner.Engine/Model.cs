using Microsoft.EntityFrameworkCore;
using Runner.Engine.Packaging;
namespace Runner.Engine;

public enum JobState { Pending, Running, Succeeded, DeadLetter, Cancelled, Blocked }

public sealed class Job
{
    public Guid? WorkflowId { get; set; }
    public string? StepKey { get; set; }
    public string Queue { get; set; } = "default";
    public int Priority { get; set; }
    public DateTime PriorityUtc { get; set; } = DateTime.UtcNow;
    /// <summary>A label: of all jobs with the same one, only one runs at a time (<see cref="SharedResource"/>).</summary>
    public string? Resource { get; set; }
    public string? PackageId { get; set; }
    public string? PackageVersion { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public string? IdempotencyKey { get; set; }
    public JobState State { get; set; }
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime AvailableUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public Guid? LeaseToken { get; set; }
    public string? Worker { get; set; }
    public bool CancellationRequested { get; set; }
    /// <summary>A wake arrived while the job was running; its next suspend resumes at once instead of losing the wake.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool WakeRequested { get; set; }
    public string? ErrorCode { get; set; }
    public string? ResultJson { get; set; }
}

public sealed class Schedule
{
    public string? Cron { get; set; }
    public string TimeZoneId { get; set; } = "UTC";
    public string MisfirePolicy { get; set; } = "Coalesce";
    public string? PackageId { get; set; }
    public string? PackageVersion { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public int IntervalSeconds { get; set; }
    public DateTime NextUtc { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Name { get; set; }
    /// <summary>An occurrence must have succeeded this many seconds after its due time, or a <c>schedule_missed</c> alert is raised.</summary>
    public int? DeadlineSeconds { get; set; }
    /// <summary>Attempts of each job this schedule creates. Use 1 for work that must not be repeated after a failure.</summary>
    public int MaxAttempts { get; set; } = 5;
    /// <summary>Learn what successful runs usually do and raise an <c>unusual_run</c> alert for one that differs.</summary>
    public bool WatchUnusual { get; set; }
    /// <summary>One of <see cref="OverlapPolicies"/>.</summary>
    public string OverlapPolicy { get; set; } = OverlapPolicies.Allow;
    /// <summary>The newest job of this schedule. Written under the admission lock, so an overlap is decided for the whole cluster.</summary>
    public Guid? LastJobId { get; set; }
    /// <summary>A <see cref="CalendarRule"/> as JSON; replaces <see cref="Cron"/>.</summary>
    public string? Rule { get; set; }
    /// <summary>Name of the <see cref="HolidayCalendar"/> on whose days off this schedule does not run.</summary>
    public string? HolidayCalendar { get; set; }
    /// <summary>The schedule that starts when a run of this one succeeds.</summary>
    public Guid? OnSuccessId { get; set; }
    /// <summary>The schedule that starts when a run of this one fails for good.</summary>
    public Guid? OnFailureId { get; set; }
    /// <summary>Goes to every job of this schedule, see <see cref="Job.Resource"/>.</summary>
    public string? Resource { get; set; }
    /// <summary>Local time (<c>HH:mm</c>) by which the result is needed; <see cref="RunForecast"/> warns before it is late.</summary>
    public string? ReadyBy { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, System.ComponentModel.DataAnnotations.Schema.NotMapped] public bool HasFollowUp => OnSuccessId is not null || OnFailureId is not null;
    public int Revision { get; set; }
}

public sealed class HolidayCalendar
{
    public string Name { get; set; } = "";
    /// <summary>Weekly days off, 0 is Sunday.</summary>
    public string DaysOffJson { get; set; } = "[6,0]";
    /// <summary>Date → description.</summary>
    public string DatesJson { get; set; } = "{}";
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>One due occurrence of a schedule (or one manual run) and the job it created, if any.</summary>
public sealed class ScheduleRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScheduleId { get; set; }
    public DateTime DueUtc { get; set; }
    public Guid? JobId { get; set; }
    public bool Manual { get; set; }
    /// <summary>When the deadline check is still open; null when there is no deadline or it was settled.</summary>
    public DateTime? CheckUtc { get; set; }
    public bool Missed { get; set; }
    /// <summary>Left out because the previous run had not finished.</summary>
    public bool Overlapped { get; set; }
    /// <summary>The day this run stands for when somebody asked to run a range of days again.</summary>
    public DateOnly? Day { get; set; }
    /// <summary>A day of such a range, a file or a follow-up whose turn has not come: they start one after the other.</summary>
    public bool Waiting { get; set; }
    /// <summary>What started this run apart from the timetable and people: one of <see cref="RunCauses"/>. Such a run has a <see cref="Day"/> too.</summary>
    public string? Cause { get; set; }
    /// <summary>The schedule that this run follows.</summary>
    public Guid? CauseId { get; set; }
    /// <summary>Full path of the file that arrived; follow-ups receive it as well.</summary>
    public string? InputFile { get; set; }
    /// <summary>Names of all files as JSON when several started this run together; <see cref="InputFile"/> is the first of them.</summary>
    public string? InputFiles { get; set; }
    /// <summary>When the job has ended, the schedule may start another one. Cleared together with that decision.</summary>
    public bool Follow { get; set; }
}

public static class RunCauses { public const string File = "file", After = "after"; }

public sealed class RunnerDb(DbContextOptions<RunnerDb> options) : DbContext(options)
{
    public DbSet<WorkerNode> WorkerNodes => Set<WorkerNode>();
    public DbSet<ClusterLease> ClusterLeases => Set<ClusterLease>();
    public DbSet<JobDependency> JobDependencies => Set<JobDependency>();
    public DbSet<WorkflowRun> Workflows => Set<WorkflowRun>();
    public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Schedule> Schedules => Set<Schedule>();
    public DbSet<ScheduleRun> ScheduleRuns => Set<ScheduleRun>();
    public DbSet<RunMeasurement> RunMeasurements => Set<RunMeasurement>();
    public DbSet<RunBaseline> RunBaselines => Set<RunBaseline>();
    public DbSet<RunDifference> RunDifferences => Set<RunDifference>();
    public DbSet<PackageChange> PackageChanges => Set<PackageChange>();
    public DbSet<PluginPackage> PluginPackages => Set<PluginPackage>();
    public DbSet<PluginChannel> PluginChannels => Set<PluginChannel>();
    public DbSet<ExecutionAttempt> Attempts => Set<ExecutionAttempt>();
    public DbSet<JobLog> JobLogs => Set<JobLog>();
    public DbSet<JobAlert> Alerts => Set<JobAlert>();
    public DbSet<ApplicationRecord> Applications => Set<ApplicationRecord>();
    public DbSet<HolidayCalendar> HolidayCalendars => Set<HolidayCalendar>();
    public DbSet<ConnectionRecord> Connections => Set<ConnectionRecord>();
    public DbSet<AlertRoute> AlertRoutes => Set<AlertRoute>();
    public DbSet<AlertDelivery> AlertDeliveries => Set<AlertDelivery>();
    public DbSet<MaintenanceWindow> MaintenanceWindows => Set<MaintenanceWindow>();
    public DbSet<FileTrigger> FileTriggers => Set<FileTrigger>();
    public DbSet<FileArrival> FileArrivals => Set<FileArrival>();
    public DbSet<SharedResource> SharedResources => Set<SharedResource>();
    public DbSet<ScheduleFailure> ScheduleFailures => Set<ScheduleFailure>();
    public DbSet<ScheduleForecast> ScheduleForecasts => Set<ScheduleForecast>();
    public DbSet<JobCheckpoint> Checkpoints => Set<JobCheckpoint>();
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, RunnerModelCacheKeyFactory>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<WorkerNode>().HasKey(x => x.Id);
        b.Entity<WorkerNode>().Property(x => x.Id).HasMaxLength(160);
        b.Entity<WorkerNode>().HasIndex(x => x.HeartbeatUtc);
        b.Entity<ClusterLease>().HasKey(x => x.Name);
        b.Entity<ClusterLease>().HasData(new ClusterLease { Name = "admission", UntilUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new ClusterLease { Name = "packages", UntilUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            new ClusterLease { Name = "scheduler", UntilUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        b.Entity<ClusterLease>().Property(x => x.Name).HasMaxLength(120);
        b.Entity<JobDependency>().HasKey(x => new { x.JobId, x.DependsOnJobId });
        b.Entity<JobDependency>().HasIndex(x => x.DependsOnJobId);
        b.Entity<AuditRecord>().HasIndex(x => x.StartedUtc);
        b.Entity<Job>().Property(x => x.Queue).HasMaxLength(64);
        b.Entity<Job>().HasIndex(x => new { x.State, x.PriorityUtc });
        b.Entity<Job>().HasIndex(x => new { x.PackageId, x.State, x.LeaseUntilUtc });
        b.Entity<Job>().HasIndex(x => new { x.WorkflowId, x.StepKey }).IsUnique();
        b.Entity<Job>().Property(x => x.StepKey).HasMaxLength(64);
        b.Entity<PackageChange>().HasIndex(x => new { x.PackageId, x.Revision }).IsUnique();
        b.Entity<PluginPackage>().HasKey(x => new { x.PackageId, x.Version });
        b.Entity<PluginPackage>().Property(x => x.PackageId).HasMaxLength(48);
        b.Entity<PluginPackage>().Property(x => x.Version).HasMaxLength(64);
        b.Entity<PluginChannel>().HasKey(x => x.PackageId);
        b.Entity<PluginChannel>().Property(x => x.PackageId).HasMaxLength(48);
        b.Entity<PluginChannel>().Property(x => x.ActiveVersion).HasMaxLength(64);
        b.Entity<Job>().Property(x => x.PackageId).HasMaxLength(48);
        b.Entity<Job>().Property(x => x.PackageVersion).HasMaxLength(64);
        b.Entity<Schedule>().Property(x => x.PackageId).HasMaxLength(48);
        b.Entity<Schedule>().Property(x => x.PackageVersion).HasMaxLength(64);
        b.Entity<ExecutionAttempt>().HasIndex(x => new { x.JobId, x.StartedUtc });
        b.Entity<ExecutionAttempt>().HasIndex(x => x.StartedUtc);
        b.Entity<ExecutionAttempt>().HasIndex(x => x.FinishedUtc);
        b.Entity<JobLog>().HasIndex(x => new { x.JobId, x.TimestampUtc });
        b.Entity<JobLog>().HasIndex(x => x.TimestampUtc);
        b.Entity<JobAlert>().HasIndex(x => new { x.DeliveryState, x.NextDeliveryUtc });
        b.Entity<JobAlert>().HasIndex(x => x.CreatedUtc);
        b.Entity<Job>().HasIndex(x => new { x.State, x.AvailableUtc });
        b.Entity<Job>().HasIndex(x => x.LeaseUntilUtc);
        b.Entity<Job>().HasIndex(x => x.CreatedUtc);
        b.Entity<Job>().HasIndex(x => x.FinishedUtc);
        b.Entity<Job>().HasIndex(x => x.IdempotencyKey).IsUnique();
        b.Entity<Job>().Property(x => x.Type).HasMaxLength(120);
        b.Entity<Job>().Property(x => x.IdempotencyKey).HasMaxLength(160);
        b.Entity<Schedule>().HasIndex(x => new { x.Enabled, x.NextUtc });
        b.Entity<Schedule>().Property(x => x.Name).HasMaxLength(120);
        b.Entity<ScheduleRun>().HasIndex(x => new { x.ScheduleId, x.DueUtc, x.Manual }).IsUnique();
        b.Entity<ScheduleRun>().HasIndex(x => x.CheckUtc);
        b.Entity<ScheduleRun>().HasIndex(x => x.DueUtc);
        b.Entity<ScheduleRun>().HasIndex(x => new { x.Waiting, x.DueUtc });
        b.Entity<RunBaseline>().HasKey(x => x.ScheduleId);
        b.Entity<RunBaseline>().Property(x => x.ScheduleId).ValueGeneratedNever();
        b.Entity<RunDifference>().HasKey(x => x.JobId);
        b.Entity<RunDifference>().Property(x => x.JobId).ValueGeneratedNever();
        b.Entity<RunDifference>().HasIndex(x => x.FinishedUtc);
        b.Entity<RunMeasurement>().HasKey(x => x.JobId);
        b.Entity<RunMeasurement>().Property(x => x.JobId).ValueGeneratedNever();
        b.Entity<RunMeasurement>().HasIndex(x => new { x.ScheduleId, x.FinishedUtc });
        b.Entity<ApplicationRecord>().HasKey(x => x.Name);
        b.Entity<ApplicationRecord>().Property(x => x.Name).HasMaxLength(64);
        b.Entity<ScheduleRun>().HasIndex(x => x.JobId);
        b.Entity<Schedule>().Property(x => x.OverlapPolicy).HasMaxLength(16);
        b.Entity<Schedule>().Property(x => x.HolidayCalendar).HasMaxLength(64);
        b.Entity<HolidayCalendar>().HasKey(x => x.Name);
        b.Entity<HolidayCalendar>().Property(x => x.Name).HasMaxLength(64);
        b.Entity<ConnectionRecord>().HasKey(x => new { x.Kind, x.Name });
        b.Entity<ConnectionRecord>().Property(x => x.Kind).HasMaxLength(16);
        b.Entity<ConnectionRecord>().Property(x => x.Name).HasMaxLength(64);
        b.Entity<JobAlert>().HasIndex(x => new { x.Routed, x.CreatedUtc });
        b.Entity<AlertRoute>().Property(x => x.Name).HasMaxLength(120);
        b.Entity<AlertDelivery>().Property(x => x.GroupKey).HasMaxLength(200);
        b.Entity<AlertDelivery>().Property(x => x.State).HasMaxLength(16);
        b.Entity<AlertDelivery>().HasIndex(x => new { x.AlertId, x.RouteId }).IsUnique();
        b.Entity<AlertDelivery>().HasIndex(x => new { x.State, x.NextUtc });
        b.Entity<AlertDelivery>().HasIndex(x => new { x.RouteId, x.GroupKey, x.CreatedUtc });
        b.Entity<AlertDelivery>().HasIndex(x => x.CreatedUtc);
        b.Entity<ScheduleRun>().Property(x => x.Cause).HasMaxLength(16);
        b.Entity<ScheduleRun>().HasIndex(x => new { x.Follow, x.DueUtc });
        b.Entity<MaintenanceWindow>().Property(x => x.Note).HasMaxLength(200);
        b.Entity<MaintenanceWindow>().HasIndex(x => x.ToUtc);
        b.Entity<FileTrigger>().HasIndex(x => x.ScheduleId);
        b.Entity<FileTrigger>().Property(x => x.Mode).HasMaxLength(16);
        b.Entity<Schedule>().Property(x => x.ReadyBy).HasMaxLength(5);
        b.Entity<Job>().Property(x => x.Resource).HasMaxLength(SharedResource.MaxName);
        b.Entity<Job>().HasIndex(x => x.Resource).HasFilter(Database.IsSqlServer() ? "[Resource] IS NOT NULL" : "\"Resource\" IS NOT NULL");
        b.Entity<Schedule>().Property(x => x.Resource).HasMaxLength(SharedResource.MaxName);
        b.Entity<SharedResource>().HasKey(x => x.Name);
        b.Entity<SharedResource>().Property(x => x.Name).HasMaxLength(SharedResource.MaxName);
        b.Entity<ScheduleFailure>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<ScheduleFailure>().Property(x => x.ErrorCode).HasMaxLength(256);
        b.Entity<ScheduleFailure>().Property(x => x.Fingerprint).HasMaxLength(16);
        b.Entity<ScheduleFailure>().Property(x => x.Solution).HasMaxLength(ScheduleFailure.MaxSolution);
        b.Entity<ScheduleFailure>().Property(x => x.SolvedBy).HasMaxLength(256);
        b.Entity<ScheduleFailure>().HasIndex(x => new { x.ScheduleId, x.FailedUtc });
        b.Entity<ScheduleFailure>().HasIndex(x => x.JobId);
        b.Entity<ScheduleForecast>().HasKey(x => x.ScheduleId);
        b.Entity<ScheduleForecast>().Property(x => x.ScheduleId).ValueGeneratedNever();
        b.Entity<ScheduleForecast>().HasIndex(x => x.CheckUtc);
        b.Entity<FileArrival>().HasKey(x => new { x.TriggerId, x.Name });
        b.Entity<FileArrival>().Property(x => x.Name).HasMaxLength(FileArrival.MaxName);
        b.Entity<JobCheckpoint>().HasKey(x => new { x.JobId, x.Key });
        b.Entity<JobCheckpoint>().Property(x => x.Key).HasMaxLength(400);
        // Module entities are added before provider conventions so they get the same collation/UTC handling.
        foreach (var module in RunnerModules.All) module.ConfigureModel(b);
        if (Database.IsSqlServer()) b.HasDefaultSchema("dbo");
        if (Database.IsSqlServer())
            foreach (var entity in b.Model.GetEntityTypes())
                foreach (var property in entity.GetProperties().Where(p => p.ClrType == typeof(string)))
                    property.SetCollation("Latin1_General_100_BIN2");
        foreach (var entity in b.Model.GetEntityTypes())
            foreach (var property in entity.GetProperties())
                if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                    property.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                        value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc)));
    }
}

public sealed class RunnerOptions
{
    public int MaxIdlePollSeconds { get; set; } = 30;
    public int NodeHeartbeatSeconds { get; set; } = 10;
    public int SchedulerSeconds { get; set; } = 5;
    public int MaintenanceSeconds { get; set; } = 300;
    public int MaxPendingJobs { get; set; } = 100000;
    public string[] Queues { get; set; } = ["default"];
    public string[] Tags { get; set; } = [];
    public string? InstanceName { get; set; }
    public int Concurrency { get; set; } = 4;
    public int PollMilliseconds { get; set; } = 1000;
    /// <summary>First re-poll delay after a node claimed work (doubling up to <see cref="PollMilliseconds"/>); 0 disables.</summary>
    public int BusyPollMilliseconds { get; set; } = 50;
    public int LeaseSeconds { get; set; } = 60;
    public int HeartbeatSeconds { get; set; } = 15;
    public int JobTimeoutSeconds { get; set; } = 300;
    public int RetentionDays { get; set; } = 14;
    public bool WorkerEnabled { get; set; } = true;
}
