using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Runner.Engine.Packaging;
namespace Runner.Host;

public static class JobInput
{
    public static bool Valid(string? type, JsonElement payload, HandlerCatalog catalog) => type is not null && catalog.Types.ContainsKey(type) &&
        payload.ValueKind == JsonValueKind.Object && Encoding.UTF8.GetByteCount(payload.GetRawText()) <= 65536;
}

public static class ScheduleEndpoints
{
    private const string InvalidTiming = "Invalid name, timetable, time zone, missed-run or overlap policy, deadline or attempt limit";

    public static void MapSchedules(this RouteGroupBuilder api)
    {
        // The dates a parameter can hold, with their values for today: the screen offers them without knowing the rules.
        api.MapGet("/run-dates", (string? timeZoneId, ClusterClock clock) =>
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId ?? "UTC", out var zone)) zone = TimeZoneInfo.Utc;
            var today = CalendarSchedule.LocalDate(clock.UtcNow, zone);
            return new { RunDates.Formats, Files = RunFiles.Names.Select(x => new { x.Name, x.Title }), Dates = RunDates.Names.Select(x => new { x.Name, x.Title, Examples = RunDates.Formats.Select(f => RunDates.Text(RunDates.Date(x.Name, today, null)!.Value, f)) }) };
        });
        var schedules = api.MapGroup("/schedules");
        schedules.MapGet("/", async (IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        { await using var db = await factory.CreateDbContextAsync(ct); return await db.Schedules.AsNoTracking().OrderBy(x => x.NextUtc).Take(100).ToListAsync(ct); });
        schedules.MapGet("/{id:guid}", async (Guid id, int? page, ScheduleService service, CancellationToken ct) =>
            await service.GetAsync(id, page ?? 0, ct) is { } details ? Results.Ok(details) : Results.NotFound());
        schedules.MapPost("/", async (SubmitSchedule input, HandlerCatalog catalog, PackageManager packages, IDbContextFactory<RunnerDb> factory, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var (plugin, payload, error) = await ResolveAsync(input.Type, input.Payload, catalog, packages, db, http, ct);
            if (error is not null) return Results.BadRequest(new { error });
            var schedule = new Schedule { PackageId = plugin?.PackageId, PackageVersion = plugin?.Version, Type = input.Type, Payload = payload, IntervalSeconds = input.IntervalSeconds,
                Cron = input.Cron, TimeZoneId = input.TimeZoneId, MisfirePolicy = input.MisfirePolicy, Name = NullIfBlank(input.Name), DeadlineSeconds = input.DeadlineSeconds, MaxAttempts = input.MaxAttempts, WatchUnusual = input.WatchUnusual, Enabled = input.Enabled,
                OverlapPolicy = input.OverlapPolicy, Rule = Json(input.Rule), HolidayCalendar = NullIfBlank(input.HolidayCalendar), OnSuccessId = input.OnSuccessId, OnFailureId = input.OnFailureId, ReadyBy = NullIfBlank(input.ReadyBy), Resource = NullIfBlank(input.Resource) };
            try
            {
                var calendar = await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct);
                ScheduleService.Validate(schedule, calendar); schedule.NextUtc = CalendarSchedule.Next(schedule, clock.UtcNow, calendar);
                await ScheduleService.CheckFollowUpsAsync(db, schedule, ct);
            }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = TimingError(e) }); }
            db.Schedules.Add(schedule);
            if (schedule.ReadyBy is not null) db.ScheduleForecasts.Add(new ScheduleForecast { ScheduleId = schedule.Id, CheckUtc = clock.UtcNow });
            await db.SaveChangesAsync(ct); return Results.Created($"/api/schedules/{schedule.Id}", schedule);
        });
        schedules.MapPut("/{id:guid}", async (Guid id, UpdateSchedule input, ScheduleService service, HandlerCatalog catalog, PackageManager packages,
            IDbContextFactory<RunnerDb> factory, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var type = await db.Schedules.Where(x => x.Id == id).Select(x => x.Type).SingleOrDefaultAsync(ct);
            if (type is null) return Results.NotFound();
            var (plugin, payload, error) = await ResolveAsync(type, input.Payload, catalog, packages, db, http, ct);
            if (error is not null) return Results.BadRequest(new { error });
            http.Items["RunnerAudit"] = new { schedule = id, action = "edit", input.Revision };
            try
            {
                var edit = new ScheduleEdit(NullIfBlank(input.Name), payload, plugin?.PackageId, plugin?.Version, input.IntervalSeconds, input.Cron, input.TimeZoneId, input.MisfirePolicy, input.DeadlineSeconds, input.MaxAttempts, input.WatchUnusual,
                    input.OverlapPolicy, Json(input.Rule), NullIfBlank(input.HolidayCalendar), input.OnSuccessId, input.OnFailureId, NullIfBlank(input.ReadyBy), NullIfBlank(input.Resource));
                return Result(await service.UpdateAsync(id, edit, input.Revision, clock.UtcNow, ct));
            }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = TimingError(e) }); }
        });
        schedules.MapPost("/{id:guid}/enabled", async (Guid id, ToggleSchedule input, ScheduleService service, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, enabled = input.Enabled };
            try { return Result(await service.SetEnabledAsync(id, input.Enabled, clock.UtcNow, ct)); }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = e.Message == ScheduleService.NeedsFileText ? e.Message : "The schedule has no future occurrence" }); }
        });
        schedules.MapPost("/{id:guid}/run", async (Guid id, ScheduleService service, ClusterClock clock, CancellationToken ct) =>
            await service.RunNowAsync(id, clock.UtcNow, ct) switch
            {
                (ScheduleChange.Done, { } job) => Results.Created($"/api/jobs/{job}", new { id = job }),
                (ScheduleChange.NotFound, _) => Results.NotFound(),
                (ScheduleChange.NeedsFile, _) => Results.Conflict(new { error = "This schedule receives a file and starts only when one arrives" }),
                (ScheduleChange.Busy, _) => Results.Conflict(new { error = "The previous run has not finished, and this schedule does not run twice at the same time" }),
                _ => Results.Conflict(new { error = "Outstanding job capacity reached" })
            }).RequireRateLimiting("submission");
        // One run for each day of a range, for example after a mistake was corrected. The first request only shows what would run.
        schedules.MapGet("/{id:guid}/days", async (Guid id, DateOnly from, DateOnly to, bool? every, ScheduleService service, ClusterClock clock, CancellationToken ct) =>
        {
            try { return await service.RangeAsync(id, from, to, every ?? false, clock.UtcNow, ct) is { } days ? Results.Ok(days) : Results.NotFound(); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        schedules.MapPost("/{id:guid}/days", async (Guid id, RunDays input, ScheduleService service, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, action = "run-days", input.From, input.To, input.Every };
            try
            {
                return await service.RunRangeAsync(id, input.From, input.To, input.Every, clock.UtcNow, ct) switch
                {
                    (ScheduleChange.Done, var days) => Results.Ok(new { days }),
                    (ScheduleChange.NotFound, _) => Results.NotFound(),
                    _ => Results.Conflict(new { error = "The days requested before have not finished" })
                };
            }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        }).RequireRateLimiting("submission");
        schedules.MapDelete("/{id:guid}/days", async (Guid id, ScheduleService service, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, action = "stop-days" };
            return Results.Ok(new { stopped = await service.StopRangeAsync(id, ct) });
        });
        schedules.MapPost("/{id:guid}/runs/{jobId:guid}/normal", async (Guid id, Guid jobId, ScheduleService service, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, job = jobId, action = "accept-unusual-run" };
            return await service.AcceptRunAsync(id, jobId, ct) ? Results.NoContent() : Results.NotFound();
        });
        schedules.MapDelete("/{id:guid}", async (Guid id, ScheduleService service, CancellationToken ct) =>
            await service.LinkedAsync(id, ct) is { } linked ? Results.Conflict(new { error = linked }) : await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());
    }

    private static IResult Result(ScheduleChange change) => change switch
    {
        ScheduleChange.Done => Results.NoContent(),
        ScheduleChange.NotFound => Results.NotFound(),
        _ => Results.Conflict(new { error = "The schedule changed. Refresh and retry." })
    };
    private static string? Json(CalendarRule? rule) => rule is null ? null : JsonSerializer.Serialize(rule, JsonSerializerOptions.Web);
    // The few messages that help an operator; anything else, such as a parser's text, is replaced by the general one.
    private static string TimingError(Exception e) => e.Message is var text && (text.StartsWith("Waiting for", StringComparison.Ordinal) || text.StartsWith("Unknown holiday", StringComparison.Ordinal) ||
        text.StartsWith("The rule has", StringComparison.Ordinal) || text.StartsWith("Cron expression has", StringComparison.Ordinal) ||
        text.StartsWith("Invalid time by", StringComparison.Ordinal) || text.StartsWith("Invalid label", StringComparison.Ordinal) || text == ScheduleService.NeedsFileText || text.StartsWith("The schedule to start", StringComparison.Ordinal) || text.StartsWith("These schedules would", StringComparison.Ordinal)) ? text : InvalidTiming;
    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool IsTimingError(Exception e) => e is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or Cronos.CronFormatException;

    private static async Task<(PluginRequest? Plugin, string Payload, string? Error)> ResolveAsync(string? type, JsonElement payload, HandlerCatalog catalog,
        PackageManager packages, RunnerDb db, HttpContext http, CancellationToken ct)
    {
        if (!JobInput.Valid(type, payload, catalog)) return (null, "", "Invalid handler or payload");
        if (await HostModules.PayloadErrorAsync(http.RequestServices, type!, payload, db, ct, true) is { } error) return (null, "", error);
        if (type != PackageJobHandler.JobType) return (null, payload.GetRawText(), null);
        try { var plugin = await packages.PinAsync(payload, ct); return (plugin, JsonSerializer.Serialize(plugin, JsonSerializerOptions.Web), null); }
        catch (PackageException e) { return (null, "", e.Message); }
    }
}
public sealed record SubmitSchedule(string Type, JsonElement Payload, int IntervalSeconds = 60, string? Cron = null, string TimeZoneId = "UTC", string MisfirePolicy = "Coalesce",
    string? Name = null, int? DeadlineSeconds = null, int MaxAttempts = 5, bool WatchUnusual = false, bool Enabled = true,
    string OverlapPolicy = OverlapPolicies.Allow, CalendarRule? Rule = null, string? HolidayCalendar = null, Guid? OnSuccessId = null, Guid? OnFailureId = null, string? ReadyBy = null, string? Resource = null);
public sealed record UpdateSchedule(JsonElement Payload, int Revision, int IntervalSeconds = 60, string? Cron = null, string TimeZoneId = "UTC", string MisfirePolicy = "Coalesce",
    string? Name = null, int? DeadlineSeconds = null, int? MaxAttempts = null, bool? WatchUnusual = null,
    string? OverlapPolicy = null, CalendarRule? Rule = null, string? HolidayCalendar = null, Guid? OnSuccessId = null, Guid? OnFailureId = null, string? ReadyBy = null, string? Resource = null);
public sealed record ToggleSchedule(bool Enabled);
public sealed record RunDays(DateOnly From, DateOnly To, bool Every = false);
