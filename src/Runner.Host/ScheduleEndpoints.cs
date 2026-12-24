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
                OverlapPolicy = input.OverlapPolicy, Rule = Json(input.Rule), HolidayCalendar = NullIfBlank(input.HolidayCalendar) };
            try
            {
                var calendar = await WorkCalendar.LoadAsync(db, schedule.HolidayCalendar, ct);
                ScheduleService.Validate(schedule, calendar); schedule.NextUtc = CalendarSchedule.Next(schedule, clock.UtcNow, calendar);
            }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = TimingError(e) }); }
            db.Schedules.Add(schedule); await db.SaveChangesAsync(ct); return Results.Created($"/api/schedules/{schedule.Id}", schedule);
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
                    input.OverlapPolicy, Json(input.Rule), NullIfBlank(input.HolidayCalendar));
                return Result(await service.UpdateAsync(id, edit, input.Revision, clock.UtcNow, ct));
            }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = TimingError(e) }); }
        });
        schedules.MapPost("/{id:guid}/enabled", async (Guid id, ToggleSchedule input, ScheduleService service, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, enabled = input.Enabled };
            try { return Result(await service.SetEnabledAsync(id, input.Enabled, clock.UtcNow, ct)); }
            catch (Exception e) when (IsTimingError(e)) { return Results.BadRequest(new { error = "The schedule has no future occurrence" }); }
        });
        schedules.MapPost("/{id:guid}/run", async (Guid id, ScheduleService service, ClusterClock clock, CancellationToken ct) =>
            await service.RunNowAsync(id, clock.UtcNow, ct) switch
            {
                (ScheduleChange.Done, { } job) => Results.Created($"/api/jobs/{job}", new { id = job }),
                (ScheduleChange.NotFound, _) => Results.NotFound(),
                (ScheduleChange.Busy, _) => Results.Conflict(new { error = "The previous run has not finished, and this schedule does not run twice at the same time" }),
                _ => Results.Conflict(new { error = "Outstanding job capacity reached" })
            }).RequireRateLimiting("submission");
        schedules.MapPost("/{id:guid}/runs/{jobId:guid}/normal", async (Guid id, Guid jobId, ScheduleService service, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { schedule = id, job = jobId, action = "accept-unusual-run" };
            return await service.AcceptRunAsync(id, jobId, ct) ? Results.NoContent() : Results.NotFound();
        });
        schedules.MapDelete("/{id:guid}", async (Guid id, ScheduleService service, CancellationToken ct) =>
            await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());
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
        text.StartsWith("The rule has", StringComparison.Ordinal) || text.StartsWith("Cron expression has", StringComparison.Ordinal)) ? text : InvalidTiming;
    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool IsTimingError(Exception e) => e is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or Cronos.CronFormatException;

    private static async Task<(PluginRequest? Plugin, string Payload, string? Error)> ResolveAsync(string? type, JsonElement payload, HandlerCatalog catalog,
        PackageManager packages, RunnerDb db, HttpContext http, CancellationToken ct)
    {
        if (!JobInput.Valid(type, payload, catalog)) return (null, "", "Invalid handler or payload");
        if (await HostModules.PayloadErrorAsync(http.RequestServices, type!, payload, db, ct) is { } error) return (null, "", error);
        if (type != PackageJobHandler.JobType) return (null, payload.GetRawText(), null);
        try { var plugin = await packages.PinAsync(payload, ct); return (plugin, JsonSerializer.Serialize(plugin, JsonSerializerOptions.Web), null); }
        catch (PackageException e) { return (null, "", e.Message); }
    }
}
public sealed record SubmitSchedule(string Type, JsonElement Payload, int IntervalSeconds = 60, string? Cron = null, string TimeZoneId = "UTC", string MisfirePolicy = "Coalesce",
    string? Name = null, int? DeadlineSeconds = null, int MaxAttempts = 5, bool WatchUnusual = false, bool Enabled = true,
    string OverlapPolicy = OverlapPolicies.Allow, CalendarRule? Rule = null, string? HolidayCalendar = null);
public sealed record UpdateSchedule(JsonElement Payload, int Revision, int IntervalSeconds = 60, string? Cron = null, string TimeZoneId = "UTC", string MisfirePolicy = "Coalesce",
    string? Name = null, int? DeadlineSeconds = null, int? MaxAttempts = null, bool? WatchUnusual = null,
    string? OverlapPolicy = null, CalendarRule? Rule = null, string? HolidayCalendar = null);
public sealed record ToggleSchedule(bool Enabled);
