using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Operations;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private ApplicationCatalog Catalog(Action<OperationOptions>? configure = null)
    { var options = new OperationOptions(); configure?.Invoke(options); return new(factory, Options.Create(options)); }
    private static ApplicationDefinition Printf => new() { FileName = "/usr/bin/printf", Arguments = ["%s"], AllowedSettings = ["Report:Day"] };

    [Fact] public async Task Applications_are_saved_with_revisions_and_used_by_every_node()
    {
        var catalog = Catalog();
        Assert.Equal(ApplicationChange.Done, await catalog.SaveAsync("report", Printf, 0, now, default));
        Assert.Equal(ApplicationChange.Conflict, await catalog.SaveAsync("report", Printf, 0, now, default));
        var changed = Printf; changed.AllowAdditionalArguments = true;
        Assert.Equal(ApplicationChange.Done, await catalog.SaveAsync("report", changed, 1, now, default));
        Assert.Equal(ApplicationChange.Conflict, await catalog.SaveAsync("report", Printf, 1, now, default));
        var other = Catalog(); // another node
        var commands = new ApplicationCommands(Options.Create(new OperationOptions()), other);
        Assert.True(await commands.IsValidAsync(new("report", ["hello"]), default)); Assert.False(await commands.IsValidAsync(new("Report"), default));
        Assert.Equal("hello", (await commands.RunAsync(new ProcessRequest("report", ["hello"]), default)).StandardOutput);
        Assert.Contains("report", (await other.LoadAsync(default)).Applications.Keys);
        Assert.Equal(ApplicationChange.Done, await catalog.DeleteAsync("report", ProcessJobHandler.JobType, default));
        Assert.False(await commands.IsValidAsync(new("report"), default));
        Assert.Equal(ApplicationChange.NotFound, await catalog.DeleteAsync("report", ProcessJobHandler.JobType, default));
    }

    [Fact] public async Task Configured_applications_win_and_used_applications_stay()
    {
        var configured = Catalog(x => x.Applications["report"] = Printf);
        Assert.Equal(ApplicationChange.Configured, await configured.SaveAsync("report", Printf, 0, now, default));
        var catalog = Catalog(); await catalog.SaveAsync("report", Printf, 0, now, default);
        await AddSchedule(x => { x.Type = ProcessJobHandler.JobType; x.Payload = """{ "application" : "report" }"""; });
        Assert.Equal(ApplicationChange.InUse, await catalog.DeleteAsync("report", ProcessJobHandler.JobType, default));
    }

    [Fact] public async Task Application_folders_restrict_new_and_existing_definitions()
    {
        await Catalog().SaveAsync("report", Printf, 0, now, default);
        Assert.NotNull(await Catalog(x => x.ApplicationFolders = ["/usr/bin"]).FindAsync("report", default));
        var limited = Catalog(x => x.ApplicationFolders = ["/usr/bi", "/opt"]);
        Assert.Null(await limited.FindAsync("report", default)); Assert.NotNull(limited.Problem("report", Printf));
        Assert.False(limited.Permitted("/opt/../usr/bin/printf")); Assert.True(limited.Permitted("/opt/app"));
    }

    [Fact] public void Unsafe_or_incomplete_definitions_are_refused()
    {
        string? Problem(Action<ApplicationDefinition> change, string name = "report") { var x = Printf; change(x); return Catalog().Problem(name, x); }
        Assert.Null(Problem(_ => { })); Assert.Null(Problem(x => x.AllowedSettings = ["Mail:*"]));
        Assert.NotNull(Problem(_ => { }, "../x")); Assert.NotNull(Problem(x => x.FileName = "printf")); Assert.NotNull(Problem(x => x.FileName = "/missing/app"));
        Assert.NotNull(Problem(x => x.FileName = "/bin/sh")); Assert.NotNull(Problem(x => x.AllowedSettings = ["*"])); Assert.NotNull(Problem(x => x.AllowedSettings = ["A=B"]));
        Assert.NotNull(Problem(x => x.SettingsFile = "../../etc/passwd")); Assert.NotNull(Problem(x => x.WorkingDirectory = "/missing")); Assert.NotNull(Problem(x => x.Arguments = null!));
        Assert.NotNull(Problem(x => x.Environment["A=B"] = "x")); Assert.NotNull(Problem(x => x.Arguments = [new string('x', ApplicationCatalog.MaxDefinitionLength)]));
    }

    [Fact] public async Task Schedule_attempts_apply_to_dispatched_and_manual_jobs()
    {
        var s = await AddSchedule(x => x.MaxAttempts = 1); var service = Schedules();
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default)); await service.RunNowAsync(s.Id, now, default);
        await using var db = factory.CreateDbContext(); Assert.Equal(2, await db.Jobs.CountAsync(x => x.MaxAttempts == 1));
        Assert.Equal(ScheduleChange.Done, await service.UpdateAsync(s.Id, Edit(s), 0, now, default)); // an older client does not send it
        Assert.Equal(1, (await db.Schedules.AsNoTracking().SingleAsync()).MaxAttempts);
        Assert.Equal(ScheduleChange.Done, await service.UpdateAsync(s.Id, Edit(s) with { MaxAttempts = 3 }, 1, now, default));
        Assert.Equal(3, (await db.Schedules.AsNoTracking().SingleAsync()).MaxAttempts);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(s.Id, Edit(s) with { MaxAttempts = 0 }, 2, now, default));
    }

    [Fact] public async Task Applications_upgrade_preserves_schedules_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Applications\"; ALTER TABLE \"Schedules\" DROP COLUMN \"MaxAttempts\";");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var read = await db.Schedules.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, "kept", 5), (read.Id, read.Name, read.MaxAttempts));
        Assert.Equal(ApplicationChange.Done, await Catalog().SaveAsync("report", Printf, 0, now, default));
    }

    [Fact] public async Task Upgrade_from_before_schedule_operations_applies_both_versions()
    {
        await AddSchedule(); await using var db = factory.CreateDbContext();
        await UndoSetupAsync(db); await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Applications\"; DROP TABLE \"ScheduleRuns\"; ALTER TABLE \"Schedules\" DROP COLUMN \"MaxAttempts\"; ALTER TABLE \"Schedules\" DROP COLUMN \"Name\"; ALTER TABLE \"Schedules\" DROP COLUMN \"DeadlineSeconds\"; ALTER TABLE \"Schedules\" DROP COLUMN \"Revision\"; ALTER TABLE \"Alerts\" DROP COLUMN \"ScheduleId\"; ALTER TABLE \"Jobs\" DROP COLUMN \"WakeRequested\";");
        await SchemaUpgrade.ApplyAllAsync(db);
        Assert.Equal(5, (await db.Schedules.AsNoTracking().SingleAsync()).MaxAttempts);
    }
}
