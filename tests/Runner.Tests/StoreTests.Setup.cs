using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Operations;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private static readonly IDataProtectionProvider Keys = new EphemeralDataProtectionProvider();
    private ConnectionCatalog Connections(OperationOptions? options = null, IDataProtectionProvider? keys = null) => new(Options.Create(options ?? new()), Options.Create(new ConnectorOptions()), factory, keys ?? Keys);
    private static Dictionary<string, string?> Secret(string key, string? value) => new() { [key] = value };

    // ---- Overlapping runs ------------------------------------------------------------------------------------------

    [Fact] public async Task A_schedule_that_skips_starts_no_second_run_while_the_first_is_unfinished()
    {
        var s = await AddSchedule(x => { x.IntervalSeconds = 60; x.OverlapPolicy = OverlapPolicies.Skip; x.DeadlineSeconds = 60; });
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default));
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddSeconds(60), default));
        Assert.Equal(ScheduleChange.Busy, (await Schedules().RunNowAsync(s.Id, now.AddSeconds(61), default)).Change);
        var first = (await Claim())!; await store.CompleteAsync(first, now.AddSeconds(70), "broken", default); // A retry is still to come.
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddSeconds(120), default));
        await using var db = factory.CreateDbContext();
        await db.Jobs.ExecuteUpdateAsync(x => x.SetProperty(y => y.State, JobState.DeadLetter));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddSeconds(180), default));
        var runs = (await Schedules().GetAsync(s.Id, 0, default))!.Runs;
        Assert.Equal(["Pending", "Skipped", "Skipped", "DeadLetter"], runs.Select(x => x.Outcome));
        // Only the runs that started have a deadline; a run left out on purpose raises no alert.
        Assert.Equal(2, await db.ScheduleRuns.CountAsync(x => x.CheckUtc != null));
    }

    [Fact] public async Task A_schedule_that_waits_starts_once_after_the_first_run_and_holds_back_no_other()
    {
        var now = this.now.AddMinutes(-10); var s = await AddSchedule(x => { x.IntervalSeconds = 60; x.NextUtc = now; x.OverlapPolicy = OverlapPolicies.Wait; });
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default));
        await AddSchedule(x => x.NextUtc = now.AddSeconds(100));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddSeconds(200), default));
        var details = (await Schedules().GetAsync(s.Id, 0, default))!;
        Assert.Equal((details.Schedule.LastJobId, now.AddSeconds(60)), (details.WaitingFor, details.Schedule.NextUtc)); Assert.NotNull(details.WaitingFor);
        await using var db = factory.CreateDbContext(); await db.Jobs.ExecuteUpdateAsync(x => x.SetProperty(y => y.State, JobState.Succeeded));
        var started = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.DispatchSchedulesAsync(now.AddSeconds(200), default)));
        Assert.Equal(1, started.Sum()); Assert.Equal(now.AddSeconds(260), (await db.Schedules.AsNoTracking().SingleAsync(x => x.Id == s.Id)).NextUtc);
        Assert.Throws<ArgumentException>(() => ScheduleService.Validate(new Schedule { IntervalSeconds = 60, OverlapPolicy = OverlapPolicies.Wait, MisfirePolicy = "Skip" }));
    }

    [Fact] public async Task Existing_schedules_and_manual_runs_may_still_overlap()
    {
        var s = await AddSchedule(x => x.IntervalSeconds = 60);
        Assert.Equal(1, await store.DispatchSchedulesAsync(now, default)); Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddSeconds(60), default));
        Assert.Equal(ScheduleChange.Done, (await Schedules().RunNowAsync(s.Id, now.AddSeconds(61), default)).Change);
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit(s) with { OverlapPolicy = "Skip" }, 0, now.AddSeconds(62), default));
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.AddSeconds(120), default)); // The manual run counts too.
        Assert.Equal(ScheduleChange.Done, await Schedules().UpdateAsync(s.Id, Edit(s), 1, now, default)); // An older client does not send it.
        await using var db = factory.CreateDbContext(); Assert.Equal("Skip", (await db.Schedules.SingleAsync()).OverlapPolicy);
    }

    // ---- Holidays --------------------------------------------------------------------------------------------------

    [Fact] public async Task A_new_holiday_moves_the_next_run_and_stops_one_that_is_already_due()
    {
        var service = Schedules(); var now = this.now.Date.AddHours(12); var today = DateOnly.FromDateTime(now);
        await service.SaveCalendarAsync("office", [], new Dictionary<DateOnly, string>(), now, default);
        var s = await AddSchedule(x => { x.HolidayCalendar = "office"; x.Cron = "0 9 * * *"; x.NextUtc = now.Date.AddDays(1).AddHours(9); });
        await service.SaveCalendarAsync("office", [], new Dictionary<DateOnly, string> { [today.AddDays(1)] = "Bridge day" }, now, default);
        var changed = (await service.GetAsync(s.Id, 0, default))!;
        Assert.Equal((1, now.Date.AddDays(2).AddHours(9)), (changed.Schedule.Revision, changed.Schedule.NextUtc)); Assert.DoesNotContain(changed.Upcoming, x => DateOnly.FromDateTime(x) == today.AddDays(1));
        await using var db = factory.CreateDbContext(); await db.Schedules.ExecuteUpdateAsync(x => x.SetProperty(y => y.NextUtc, now.Date.AddDays(1).AddHours(9)));
        Assert.Equal(0, await store.DispatchSchedulesAsync(now.Date.AddDays(1).AddHours(9), default));
        Assert.Empty(await db.ScheduleRuns.ToListAsync()); Assert.Equal(now.Date.AddDays(2).AddHours(9), (await db.Schedules.AsNoTracking().SingleAsync()).NextUtc);
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.Date.AddDays(2).AddHours(9), default));
        Assert.Equal(ScheduleChange.Busy, await service.DeleteCalendarAsync("office", default));
        Assert.Equal(ScheduleChange.Done, await service.UpdateAsync(s.Id, Edit(s) with { Cron = "0 9 * * *" }, 1, now, default));
        Assert.Equal(ScheduleChange.Done, await service.DeleteCalendarAsync("office", default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(s.Id, Edit(s) with { HolidayCalendar = "office" }, 2, now, default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveCalendarAsync("none", [0, 1, 2, 3, 4, 5, 6], new Dictionary<DateOnly, string>(), now, default));
    }

    // ---- Connections -----------------------------------------------------------------------------------------------

    [Fact] public async Task Connections_are_stored_encrypted_and_used_by_every_node()
    {
        var catalog = Connections(); var sales = new ConnectionDefinition { Provider = "Mssql", Server = "db1", Port = 1444, Database = "sales", UserName = "app", TrustCertificate = true, Options = "Command Timeout=60" };
        Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("database", "sales", sales, Secret("password", "p;w'd=1"), 0, now, default));
        Assert.Equal(ConnectionChange.Conflict, await catalog.SaveAsync("database", "sales", sales, Secret("password", "x"), 0, now, default));
        await using var db = factory.CreateDbContext(); var row = await db.Connections.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("p;w", row.DefinitionJson + row.SecretsCipher);
        var used = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder((await Connections().DatabaseAsync("sales", default))!.ConnectionString);
        Assert.Equal(("db1,1444", "sales", "app", "p;w'd=1", true, 60), (used.DataSource, used.InitialCatalog, used.UserID, used.Password, used.TrustServerCertificate, used.CommandTimeout));
        // The password is kept when nothing that decides where it goes has changed.
        Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("database", "sales", sales with { Database = "sales2" }, Secret("password", null), 1, now, default));
        Assert.Contains("p;w", (await catalog.DatabaseAsync("sales", default))!.ConnectionString);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SaveAsync("database", "sales", sales with { Server = "elsewhere" }, Secret("password", null), 2, now, default));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SaveAsync("database", "sales", sales with { Options = "Password=x" }, Secret("password", "x"), 2, now, default));
        var view = Assert.Single(await catalog.ListAsync(default)); Assert.Equal(["password"], view.Secrets); Assert.True(view.Readable);
        Assert.Equal("Mssql", (await catalog.NamesAsync(default)).Databases["sales"]);
        // Another key directory: visible, but not usable until the password is entered again.
        var lost = Connections(keys: new EphemeralDataProtectionProvider());
        Assert.False(Assert.Single(await lost.ListAsync(default)).Readable); Assert.Null(await lost.DatabaseAsync("sales", default));
        // A value cannot be moved to another connection.
        await db.Connections.ExecuteUpdateAsync(x => x.SetProperty(y => y.Name, "other")); Assert.Null(await catalog.DatabaseAsync("other", default));
    }

    [Fact] public async Task Configured_connections_win_and_used_ones_stay()
    {
        var catalog = Connections(new() { Connections = { ["main"] = new() { Provider = "Postgres", ConnectionString = "Host=x" } }, Secrets = { ["key"] = "configured" } });
        Assert.Equal(ConnectionChange.Configured, await catalog.SaveAsync("database", "main", new(), Secret("password", "x"), 0, now, default));
        Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("database", "orders", new() { Provider = "Postgres", Server = "pg", Database = "orders", UserName = "u" }, Secret("password", "pass"), 0, now, default));
        var resolved = await catalog.ResolveAsync(new() { Connections = { ["main"] = new() } }, default); Assert.Equal(["main", "orders"], resolved.Connections.Keys.Order());
        var schedule = await AddSchedule(x => { x.Type = DatabaseJobHandler.JobType; x.Payload = """{"connection":"orders","commandText":"select 1"}"""; });
        Assert.Equal(ConnectionChange.InUse, await catalog.DeleteAsync("database", "orders", default));
        await Schedules().DeleteAsync(schedule.Id, default); Assert.Equal(ConnectionChange.Done, await catalog.DeleteAsync("database", "orders", default));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SaveAsync("mail", "m", new() { Server = "s", From = "a@b.c", UserName = "u", Encrypted = false }, Secret("password", "x"), 0, now, default));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SaveAsync("http", "h", new() { BaseUrl = "file:///etc" }, new Dictionary<string, string?>(), 0, now, default));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SaveAsync("http", "h", new() { BaseUrl = "https://x" }, Secret("X-Key", "a\nb"), 0, now, default));
        Assert.Equal(ConnectionChange.Done, await catalog.SaveAsync("http", "h", new() { BaseUrl = "https://x" }, Secret("X-Key", "abc"), 0, now, default));
        Assert.Equal("abc", (await catalog.HttpAsync("h", default))!.Headers["x-key"]);
    }

    [Fact] public async Task An_application_receives_a_secret_that_jobs_and_logs_do_not_show()
    {
        var connections = Connections(); await connections.SaveAsync("secret", "short", new(), Secret("value", "abc"), 0, now, default); await connections.SaveAsync("secret", "token", new(), Secret("value", "s3cret-token"), 0, now, default);
        await connections.SaveAsync("database", "main", new() { Provider = "Postgres", Server = "pg", Database = "d", UserName = "u" }, Secret("password", "p4ssword"), 0, now, default);
        var application = new ApplicationDefinition { FileName = "/usr/bin/printenv", AllowAdditionalArguments = true, AllowedSettings = ["Api:*"], SecretSettings = { ["Api:Short"] = "secret/short", ["Api:Token"] = "secret/token", ["ConnectionStrings:Main"] = "connection/main" } };
        var catalog = Catalog(); Assert.Null(catalog.Problem("env", application)); await catalog.SaveAsync("env", application, 0, now, default);
        var commands = new ApplicationCommands(Options.Create(new OperationOptions()), catalog, connections);
        Assert.Equal("abc\n", (await commands.RunAsync(new ProcessRequest("env", ["Api__Short"]), default)).StandardOutput);
        Assert.Equal("***\n***\n", (await commands.RunAsync(new ProcessRequest("env", ["Api__Token", "ConnectionStrings__Main"]), default)).StandardOutput);
        // An isolated child resolves the same values from what its parent sends.
        var child = new ApplicationCommands(Options.Create(await connections.ResolveAsync(await catalog.LoadAsync(default), default)));
        Assert.Equal("abc\n", (await child.RunAsync(new ProcessRequest("env", ["Api__Short"]), default)).StandardOutput);
        Assert.False(await commands.IsValidAsync(new("env", Settings: new() { ["api:token"] = System.Text.Json.JsonSerializer.SerializeToElement("mine") }), default));
        Assert.Equal(ConnectionChange.InUse, await connections.DeleteAsync("secret", "token", default));
        application.SecretSettings["Api:Token"] = "secret/missing"; await catalog.SaveAsync("env", application, 1, now, default);
        Assert.Equal("application_secret_not_configured", (await Assert.ThrowsAsync<JobExecutionException>(() => commands.RunAsync(new ProcessRequest("env", ["HOME"]), default))).Code);
        application.SecretSettings["Api:Token"] = "file//etc/passwd"; Assert.NotNull(catalog.Problem("env", application));
    }

    // ---- Alert recipients ------------------------------------------------------------------------------------------

    private AlertRouteStore Routes() => new(factory, Keys);
    private static AlertRouteDefinition Mail => new("Mail", ["ops@example.com"], "smtp", DashboardUrl: "https://runner.example.com");
    private async Task<Guid> Alert(DateTime at, string code = "handler_failed", Guid? job = null, Guid? schedule = null)
    {
        await using var db = factory.CreateDbContext(); var alert = new JobAlert { Id = Guid.NewGuid(), JobId = job ?? Guid.NewGuid(), ScheduleId = schedule, JobType = "test", ErrorCode = code, CreatedUtc = at, NextDeliveryUtc = at };
        db.Alerts.Add(alert); await db.SaveChangesAsync(); return alert.Id;
    }

    [Fact] public async Task An_alert_reaches_each_matching_recipient_once()
    {
        var s = await AddSchedule(x => x.Name = "Nightly report"); await store.DispatchSchedulesAsync(now, default); await using var db = factory.CreateDbContext(); var job = (await db.Jobs.SingleAsync()).Id;
        await Alert(now.AddMinutes(-5)); // Older than the recipients.
        var all = Guid.NewGuid(); var only = Guid.NewGuid(); var missed = Guid.NewGuid(); var other = Guid.NewGuid();
        Assert.Equal(ConnectionChange.Done, await Routes().SaveAsync(all, "All", Mail, null, true, 0, now, default));
        await Routes().SaveAsync(only, "One", Mail with { Schedules = [s.Id] }, null, true, 0, now, default); await Routes().SaveAsync(missed, "Missed", Mail with { Failed = false, Unusual = false }, null, true, 0, now, default);
        await Routes().SaveAsync(other, "Other", Mail with { Schedules = [Guid.NewGuid()] }, null, true, 0, now, default);
        await Alert(now.AddSeconds(1), job: job); await Alert(now.AddSeconds(2));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Routes().RouteAsync(now.AddSeconds(3), default)));
        var sent = await db.AlertDeliveries.AsNoTracking().ToListAsync();
        Assert.Equal((2, 1, 0, 0), (sent.Count(x => x.RouteId == all), sent.Count(x => x.RouteId == only), sent.Count(x => x.RouteId == missed), sent.Count(x => x.RouteId == other)));
        Assert.Equal(0, await db.Alerts.CountAsync(x => !x.Routed));
        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Routes().ClaimAsync(now.AddSeconds(4), default)));
        Assert.Equal(3, claims.Where(x => x is not null).Select(x => x!.Value.Delivery.Id).Distinct().Count()); Assert.Equal(3, claims.Count(x => x is not null));
        var message = claims.First(x => x?.Route.Id == only)!.Value.Message;
        Assert.Equal(("Nightly report failed", $"https://runner.example.com/?job={job}"), (message.Title, message.Link)); Assert.DoesNotContain(message.Facts, x => x.Value.Contains("{}"));
        var one = claims.First(x => x is not null);
        Assert.True(await Routes().FinishAsync(one!.Value.Delivery, null, false, now.AddSeconds(5), default)); Assert.False(await Routes().FinishAsync(one!.Value.Delivery, null, false, now.AddSeconds(5), default));
        // A sender that died leaves a lease behind; the message is sent again after it.
        Assert.Null(await Routes().ClaimAsync(now.AddSeconds(60), default)); Assert.NotNull(await Routes().ClaimAsync(now.AddSeconds(100), default));
        Assert.True(await Routes().DeleteAsync(all, default)); Assert.False(await db.AlertDeliveries.AnyAsync(x => x.RouteId == all));
    }

    [Fact] public async Task Repeated_alerts_are_counted_and_not_sent_again_at_once()
    {
        var id = Guid.NewGuid(); await Routes().SaveAsync(id, "All", Mail, null, true, 0, now, default); await using var db = factory.CreateDbContext();
        for (var i = 0; i < 4; i++) { await Alert(now.AddMinutes(i)); await Routes().RouteAsync(now.AddMinutes(i), default); }
        Assert.Equal((1, 3), (await db.AlertDeliveries.CountAsync(x => x.State == "Pending"), await db.AlertDeliveries.CountAsync(x => x.State == "Quiet")));
        await Alert(now.AddMinutes(16)); await Routes().RouteAsync(now.AddMinutes(16), default);
        Assert.Equal(3, (await db.AlertDeliveries.AsNoTracking().OrderBy(x => x.CreatedUtc).LastAsync()).Similar);
        // Switched off and on again: what happened in between is not sent.
        await Routes().SaveAsync(id, "All", Mail, null, false, 1, now.AddMinutes(20), default); await Alert(now.AddMinutes(60)); Assert.False(await Routes().RouteAsync(now.AddMinutes(61), default));
        await Routes().SaveAsync(id, "All", Mail, null, true, 2, now.AddMinutes(90), default); await Routes().RouteAsync(now.AddMinutes(91), default); Assert.Equal(5, await db.AlertDeliveries.CountAsync());
        Assert.True(await store.MaintainAsync(now.AddDays(30), 14, default) is false); Assert.Equal(2, await db.AlertDeliveries.CountAsync()); // Unsent messages stay.
    }

    private sealed class Web(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
    }

    [Fact] public async Task Messages_go_to_teams_and_by_mail_without_showing_the_address()
    {
        const string address = "https://prod.logic.azure.com/workflows/x?sig=TOPSECRET"; var bodies = new List<string>(); var status = HttpStatusCode.Accepted; var mail = new FakeMail(); var connections = Connections();
        await connections.SaveAsync("mail", "smtp", new() { Server = "smtp.example.com", From = "runner@example.com" }, new Dictionary<string, string?>(), 0, now, default);
        var sender = new AlertSender(Routes(), connections, mail, new Web((r, body) => { Assert.Equal(address, r.RequestUri!.OriginalString); bodies.Add(body); return new(status); }));
        var teams = Guid.NewGuid(); var ops = Guid.NewGuid();
        await Assert.ThrowsAsync<ArgumentException>(() => Routes().SaveAsync(teams, "Teams", new("Teams"), "http://insecure", true, 0, now, default));
        await Routes().SaveAsync(teams, "Teams", new("Teams"), address, true, 0, now, default); await Routes().SaveAsync(teams, "Channel", new("Teams"), null, true, 1, now, default); await Routes().SaveAsync(ops, "Ops", Mail, null, true, 0, now, default);
        await using var db = factory.CreateDbContext(); Assert.DoesNotContain("TOPSECRET", string.Concat((await db.AlertRoutes.AsNoTracking().ToListAsync()).Select(x => x.DefinitionJson + x.SecretCipher)));
        var message = new AlertMessage("Report failed", [("Job type", "test")], "https://runner.example.com/#jobs");
        Assert.Null(await sender.SendAsync((await Routes().FindAsync(teams, default))!, message, "1", default));
        using var card = System.Text.Json.JsonDocument.Parse(bodies[0]); Assert.Equal("AdaptiveCard", card.RootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("type").GetString()); Assert.Contains("Report failed", bodies[0]);
        status = HttpStatusCode.NotFound; var problem = await sender.SendAsync((await Routes().FindAsync(teams, default))!, message, "2", default); Assert.Contains("404", problem); Assert.DoesNotContain("azure", problem);
        Assert.Null(await sender.SendAsync((await Routes().FindAsync(ops, default))!, message, "3", default)); Assert.Equal("Runner: Report failed", Assert.Single(mail.Sent).Subject);
        Assert.Equal(ConnectionChange.InUse, await connections.DeleteAsync("mail", "smtp", default));
    }

    // ---- Outside monitor -------------------------------------------------------------------------------------------

    [Fact] public async Task The_outside_monitor_hears_from_runner_at_the_chosen_interval()
    {
        var calls = 0; var status = HttpStatusCode.OK; var connections = Connections(); var life = new LifeSignal(connections, new Web((_, _) => { calls++; return new(status); }), NullLogger<LifeSignal>.Instance);
        await life.Beat(now, default); Assert.Equal(0, calls);
        await connections.SaveAsync("heartbeat", "monitor", new() { Minutes = 5 }, Secret("url", "https://monitor.example.com/ping/1"), 0, now, default);
        await life.Beat(now.AddSeconds(10), default); Assert.Equal(0, calls); // Looks again only every 30 seconds.
        await life.Beat(now.AddMinutes(1), default); await life.Beat(now.AddMinutes(3), default); Assert.Equal(1, calls);
        status = HttpStatusCode.InternalServerError; await life.Beat(now.AddMinutes(6), default); Assert.Equal(2, calls);
        status = HttpStatusCode.OK; await life.Beat(now.AddMinutes(7), default); await life.Beat(now.AddMinutes(8), default); Assert.Equal(3, calls); // Failed signals are repeated.
    }

    // ---- Upgrade ---------------------------------------------------------------------------------------------------

    /// <summary>Takes the database back to version 15.</summary>
#pragma warning disable EF1002 // fixed names only
    private static async Task UndoForesightAsync(RunnerDb db)
    {
        await UndoFailuresAsync(db);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ScheduleForecasts\"");
        if (db.Database.IsSqlServer()) await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID('DF_FileTriggers_Mode') IS NOT NULL ALTER TABLE \"FileTriggers\" DROP CONSTRAINT \"DF_FileTriggers_Mode\"");
        foreach (var (table, column) in new[] { ("Schedules", "ReadyBy"), ("ScheduleRuns", "InputFiles"), ("Alerts", "Detail"), ("FileTriggers", "Mode") })
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\"");
    }

    private static async Task UndoFailuresAsync(RunnerDb db)
    {
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ScheduleFailures\"; DROP TABLE \"SharedResources\"");
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer() ? "DROP INDEX \"IX_Jobs_Resource\" ON \"Jobs\"" : "DROP INDEX \"IX_Jobs_Resource\"");
        foreach (var table in new[] { "Jobs", "Schedules" }) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" DROP COLUMN \"Resource\"");
    }

    private static async Task UndoAutomationAsync(RunnerDb db)
    {
        await UndoForesightAsync(db);
        var mssql = db.Database.IsSqlServer();
        foreach (var table in new[] { "MaintenanceWindows", "FileTriggers", "FileArrivals" }) await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{table}\"");
        await db.Database.ExecuteSqlRawAsync(mssql ? "DROP INDEX \"IX_ScheduleRuns_Follow_DueUtc\" ON \"ScheduleRuns\"" : "DROP INDEX \"IX_ScheduleRuns_Follow_DueUtc\"");
        if (mssql) await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID('DF_ScheduleRuns_Follow') IS NOT NULL ALTER TABLE \"ScheduleRuns\" DROP CONSTRAINT \"DF_ScheduleRuns_Follow\"");
        foreach (var (table, column) in new[] { ("Schedules", "OnSuccessId"), ("Schedules", "OnFailureId"), ("ScheduleRuns", "Cause"), ("ScheduleRuns", "CauseId"), ("ScheduleRuns", "InputFile"), ("ScheduleRuns", "Follow"), ("AlertRoutes", "NextSummaryUtc") })
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\"");
    }

    private static async Task UndoRunDaysAsync(RunnerDb db)
    {
        await UndoAutomationAsync(db);
        var mssql = db.Database.IsSqlServer();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"RunBaselines\"; DROP TABLE \"RunDifferences\""); await db.Database.ExecuteSqlRawAsync(mssql ? "DROP INDEX \"IX_ScheduleRuns_Waiting_DueUtc\" ON \"ScheduleRuns\"" : "DROP INDEX \"IX_ScheduleRuns_Waiting_DueUtc\"");
        if (mssql) await db.Database.ExecuteSqlRawAsync("IF OBJECT_ID('DF_ScheduleRuns_Waiting') IS NOT NULL ALTER TABLE \"ScheduleRuns\" DROP CONSTRAINT \"DF_ScheduleRuns_Waiting\"");
        foreach (var column in new[] { "Day", "Waiting" }) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"ScheduleRuns\" DROP COLUMN \"{column}\"");
    }

    private static async Task UndoSetupAsync(RunnerDb db)
    {
        await UndoRunDaysAsync(db);
        foreach (var table in new[] { "HolidayCalendars", "Connections", "AlertRoutes", "AlertDeliveries" }) await db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{table}\"");
        foreach (var (table, index) in new[] { ("Alerts", "IX_Alerts_Routed_CreatedUtc"), ("ScheduleRuns", "IX_ScheduleRuns_JobId") }) await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer() ? $"DROP INDEX \"{index}\" ON \"{table}\"" : $"DROP INDEX \"{index}\"");
        foreach (var (table, column) in new[] { ("Alerts", "Routed"), ("ScheduleRuns", "Overlapped"), ("Schedules", "OverlapPolicy"), ("Schedules", "LastJobId"), ("Schedules", "Rule"), ("Schedules", "HolidayCalendar") }) await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\"");
    }
#pragma warning restore EF1002

    [Fact] public async Task Setup_upgrade_preserves_schedules_and_alerts_and_is_repeatable()
    {
        var s = await AddSchedule(x => x.Name = "kept"); await store.DispatchSchedulesAsync(now, default); await Alert(now); await using var db = factory.CreateDbContext();
        await UndoSetupAsync(db); await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        var read = await db.Schedules.AsNoTracking().SingleAsync(); Assert.Equal((s.Id, "kept", "Allow"), (read.Id, read.Name, read.OverlapPolicy));
        Assert.Equal((1, 1), (await db.ScheduleRuns.CountAsync(x => !x.Overlapped), await db.Alerts.CountAsync(x => !x.Routed)));
        Assert.Equal(1, await store.DispatchSchedulesAsync(now.AddHours(1), default));
        await Routes().SaveAsync(Guid.NewGuid(), "All", Mail, null, true, 0, now.AddHours(1), default); await Alert(now.AddHours(2)); await Routes().RouteAsync(now.AddHours(2), default); Assert.Equal(1, await db.AlertDeliveries.CountAsync());
        Assert.Equal(ConnectionChange.Done, await Connections().SaveAsync("secret", "x", new(), Secret("value", "y"), 0, now, default)); await Schedules().SaveCalendarAsync("c", [0], new Dictionary<DateOnly, string>(), now, default);
        db.AlertDeliveries.Add(new AlertDelivery { AlertId = (await db.AlertDeliveries.SingleAsync()).AlertId, RouteId = (await db.AlertRoutes.SingleAsync()).Id });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
