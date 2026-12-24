using System.Data.Common;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Host;

public sealed record SaveConnection(ConnectionDefinition Definition, Dictionary<string, string?>? Secrets = null, int Revision = 0);
/// <param name="To">Mail connections only: who receives the test message.</param>
public sealed record TestConnection(string? To = null);
/// <param name="Address">Teams only: a new address, or null to keep the stored one.</param>
public sealed record SaveAlertRoute(string Name, AlertRouteDefinition Definition, string? Address = null, bool Enabled = true, int Revision = 0);
public sealed record SaveFileTrigger(FileTriggerDefinition Definition, int Revision = 0);
public sealed record PlanMaintenance(DateTimeOffset To, DateTimeOffset? From = null, string? Note = null);
public sealed record SaveCalendar(int[] DaysOff, Dictionary<DateOnly, string> Dates);

/// <summary>Set-up in the dashboard: connections and secret values, alert recipients, folders to watch (all Admin only), holiday calendars and maintenance. Secrets go in and never come out.</summary>
public static class SetupEndpoints
{
    public const string TestClient = "runner-connection-test";

    public static void MapSetup(this RouteGroupBuilder api)
    {
        var connections = api.MapGroup("/connections");
        connections.MapGet("/", async (ConnectionCatalog catalog, IConfiguration configuration, CancellationToken ct) => new
        {
            connections = await catalog.ListAsync(ct),
            configured = catalog.Configured.OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).Select(x => new { kind = x.Kind, name = x.Name }),
            // Without a chosen directory the encryption keys belong to one server and one user account.
            keysKept = !string.IsNullOrEmpty(configuration["Security:KeyDirectory"])
        });
        connections.MapPut("/{kind}/{name}", async (string kind, string name, SaveConnection input, ConnectionCatalog catalog, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            if (input.Definition is null) return Results.BadRequest(new { error = "The connection is incomplete" });
            http.Items["RunnerAudit"] = new { kind, name = Short(name), action = input.Revision == 0 ? "create" : "edit", secretsChanged = input.Secrets?.Values.Any(x => x is not null) ?? false };
            try { return Result(await catalog.SaveAsync(kind, name, input.Definition, input.Secrets ?? [], input.Revision, clock.UtcNow, ct)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        connections.MapDelete("/{kind}/{name}", async (string kind, string name, ConnectionCatalog catalog, CancellationToken ct) => Result(await catalog.DeleteAsync(kind, name, ct)));
        connections.MapPost("/{kind}/{name}/test", async (string kind, string name, TestConnection input, ConnectionCatalog catalog, IMailSender mail, IHttpClientFactory clients, LifeSignal life, CancellationToken ct) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try { return Results.Ok(await TestAsync(kind, name, input.To, catalog, mail, clients, life, timeout.Token)); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Ok(new { ok = false, message = "No answer within 20 seconds" }); }
        }).RequireRateLimiting("submission");

        var routes = api.MapGroup("/alert-routes");
        routes.MapGet("/", async (AlertRouteStore store, ConnectionCatalog catalog, IDbContextFactory<RunnerDb> factory, IOptions<AlertOptions> options, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return new
            {
                routes = await store.ListAsync(ct), mailConnections = (await catalog.NamesAsync(ct)).Mail.Order(StringComparer.Ordinal), deliveryEnabled = options.Value.DeliveryEnabled,
                schedules = await db.Schedules.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Type).Select(x => new { x.Id, name = x.Name ?? x.Type }).Take(500).ToListAsync(ct)
            };
        });
        routes.MapPut("/{id:guid}", async (Guid id, SaveAlertRoute input, AlertRouteStore store, ConnectionCatalog catalog, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            if (input.Definition is null || input.Name is null) return Results.BadRequest(new { error = "The recipient is incomplete" });
            http.Items["RunnerAudit"] = new { route = id, kind = input.Definition.Kind is "Mail" or "Teams" ? input.Definition.Kind : null, enabled = input.Enabled, input.Revision };
            if (input.Definition is { Kind: "Mail", Connection: { Length: > 0 } connection } && !(await catalog.NamesAsync(ct)).Mail.Contains(connection)) return Results.BadRequest(new { error = "Unknown mail connection" });
            try { return Result(await store.SaveAsync(id, input.Name.Trim(), input.Definition, string.IsNullOrWhiteSpace(input.Address) ? null : input.Address.Trim(), input.Enabled, input.Revision, clock.UtcNow, ct)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        routes.MapDelete("/{id:guid}", async (Guid id, AlertRouteStore store, CancellationToken ct) => await store.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());
        routes.MapPost("/{id:guid}/test", async (Guid id, AlertRouteStore store, AlertSender sender, CancellationToken ct) =>
        {
            if (await store.FindAsync(id, ct) is not { } route) return Results.NotFound();
            var message = new AlertMessage("Test message", [("What happened", "Nothing. Someone tested this recipient in Runner"), ("Recipient", route.Name)], AlertRouteStore.Read(route).DashboardUrl);
            var problem = await sender.SendAsync(route, message, "test-" + Guid.NewGuid().ToString("N"), ct);
            return Results.Ok(new { ok = problem is null, message = problem ?? "The message was sent" });
        }).RequireRateLimiting("submission");

        routes.MapPost("/{id:guid}/summary", async (Guid id, AlertRouteStore store, AlertSender sender, ClusterClock clock, CancellationToken ct) =>
        {
            if (await store.FindAsync(id, ct) is not { } route) return Results.NotFound();
            var problem = await sender.SendAsync(route, await store.SummaryAsync(route, clock.UtcNow, ct), "summary-" + Guid.NewGuid().ToString("N"), ct);
            return Results.Ok(new { ok = problem is null, message = problem ?? "The summary was sent" });
        }).RequireRateLimiting("submission");

        var files = api.MapGroup("/file-triggers");
        files.MapGet("/", async (FileTriggerService service, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var schedules = await db.Schedules.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Type).Select(x => new { x.Id, name = x.Name ?? x.Type, x.Payload }).Take(500).ToListAsync(ct);
            return new { triggers = await service.ListAsync(ct), schedules = schedules.Select(x => new { x.Id, x.name, usesFile = RunFiles.Any(x.Payload) }) };
        });
        files.MapGet("/browse", (string? path, FileTriggerService service) =>
        {
            try { return Browse(path, service) is { } listing ? Results.Ok(listing) : Results.BadRequest(new { error = "This folder is not available" }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return Results.BadRequest(new { error = "Runner's user cannot read this folder" }); }
        });
        files.MapPut("/{id:guid}", async (Guid id, SaveFileTrigger input, FileTriggerService service, HttpContext http, CancellationToken ct) =>
        {
            if (input.Definition is null) return Results.BadRequest(new { error = "The trigger is incomplete" });
            http.Items["RunnerAudit"] = new { trigger = id, schedule = input.Definition.ScheduleId, enabled = input.Definition.Enabled, input.Revision };
            try { return Result(await service.SaveAsync(id, input.Definition, input.Revision, ct)); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        files.MapDelete("/{id:guid}", async (Guid id, FileTriggerService service, CancellationToken ct) => await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        var maintenance = api.MapGroup("/maintenance");
        maintenance.MapGet("/", async (MaintenanceService service, ClusterClock clock, CancellationToken ct) =>
            (await service.ListAsync(clock.UtcNow, ct)).Select(x => new { x.Id, x.FromUtc, x.ToUtc, x.Note, active = x.FromUtc <= clock.UtcNow }));
        maintenance.MapPost("/", async (PlanMaintenance input, MaintenanceService service, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            var now = clock.UtcNow; var from = input.From?.UtcDateTime ?? now;
            http.Items["RunnerAudit"] = new { action = "plan-maintenance", from, to = input.To.UtcDateTime };
            try { return Results.Ok(new { (await service.AddAsync(from, input.To.UtcDateTime, string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim(), now, ct)).Id }); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        maintenance.MapDelete("/{id:guid}", async (Guid id, MaintenanceService service, ClusterClock clock, QueueSignals signals, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { maintenance = id, action = "end" };
            if (!await service.EndAsync(id, clock.UtcNow, ct)) return Results.NotFound();
            signals.Pulse(); return Results.NoContent();
        });

        var calendars = api.MapGroup("/calendars");
        calendars.MapGet("/", async (IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return (await db.HolidayCalendars.AsNoTracking().OrderBy(x => x.Name).Take(100).ToListAsync(ct)).Select(x => new { x.Name, daysOff = JsonSerializer.Deserialize<JsonElement>(x.DaysOffJson), dates = JsonSerializer.Deserialize<JsonElement>(x.DatesJson) });
        });
        calendars.MapPut("/{name}", async (string name, SaveCalendar input, ScheduleService schedules, ClusterClock clock, HttpContext http, CancellationToken ct) =>
        {
            if (input.DaysOff is null || input.Dates is null || input.Dates.Values.Any(x => x is null)) return Results.BadRequest(new { error = "The calendar is incomplete" });
            http.Items["RunnerAudit"] = new { calendar = Short(name), dates = input.Dates.Count };
            try { await schedules.SaveCalendarAsync(name, input.DaysOff, input.Dates, clock.UtcNow, ct); return Results.NoContent(); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
        calendars.MapDelete("/{name}", async (string name, ScheduleService schedules, CancellationToken ct) => await schedules.DeleteCalendarAsync(name, ct) switch
        {
            ScheduleChange.Done => Results.NoContent(), ScheduleChange.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { error = "A schedule still uses this calendar" })
        });
    }

    /// <summary>Folders only; names of files stay on the server.</summary>
    private static object? Browse(string? path, FileTriggerService service)
    {
        var server = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(path))
        {
            var roots = service.Roots.Length > 0 ? service.Roots : OperatingSystem.IsWindows() ? [.. DriveInfo.GetDrives().Where(x => x.IsReady).Select(x => x.Name)] : ["/"];
            if (roots.Length != 1) return new { server, path = "", parent = (string?)null, folders = roots.Select(x => new { name = x, path = x }), truncated = false };
            path = roots[0];
        }
        if (!Path.IsPathFullyQualified(path)) return null;
        var folder = new DirectoryInfo(Path.GetFullPath(path));
        if (!service.Permitted(folder.FullName) || !folder.Exists) return null;
        var folders = folder.EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }).Take(1001).ToList();
        return new
        {
            server, path = folder.FullName, parent = folder.Parent is { } parent && service.Permitted(parent.FullName) ? parent.FullName : OperatingSystem.IsWindows() || service.Roots.Length > 1 ? "" : null,
            folders = folders.Take(1000).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new { name = x.Name, path = x.FullName }), truncated = folders.Count > 1000
        };
    }

    private static string Short(string name) => name.Length <= 64 ? name : name[..64];

    private static IResult Result(ConnectionChange change) => change switch
    {
        ConnectionChange.Done => Results.NoContent(),
        ConnectionChange.NotFound => Results.NotFound(),
        ConnectionChange.InUse => Results.Conflict(new { error = "It is still used by an application, a schedule or an alert recipient" }),
        ConnectionChange.Configured => Results.Conflict(new { error = "This name is defined in Runner's configuration and cannot be changed here" }),
        ConnectionChange.Full => Results.Conflict(new { error = "The limit is reached. Remove one that is no longer used" }),
        _ => Results.Conflict(new { error = "The name is already used, or someone else changed it. Refresh and retry" })
    };

    private static async Task<object> TestAsync(string kind, string name, string? to, ConnectionCatalog catalog, IMailSender mail, IHttpClientFactory clients, LifeSignal life, CancellationToken ct)
    {
        static object Say(bool ok, string message) => new { ok, message };
        const string missing = "This connection does not exist, or its password cannot be read on this server";
        switch (kind)
        {
            case ConnectionKinds.Database:
                if (await catalog.DatabaseAsync(name, ct) is not { } database) return Say(false, missing);
                await using (var connection = DatabaseCommands.CreateConnection(database))
                    // Provider messages name the server, database and user, never the password.
                    try { await connection.OpenAsync(ct); return Say(true, "Connected"); }
                    catch (Exception e) when (e is DbException or InvalidOperationException or System.Net.Sockets.SocketException) { return Say(false, e is DbException ? e.Message : "The server could not be reached"); }
            case ConnectionKinds.Http:
                if (await catalog.HttpAsync(name, ct) is not { } http) return Say(false, missing);
                using (var request = new HttpRequestMessage(HttpMethod.Get, http.BaseUrl))
                {
                    foreach (var header in http.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    try
                    {
                        using var response = await clients.CreateClient(TestClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                        return Say((int)response.StatusCode is not (401 or 403 or >= 500), $"The server answered with status {(int)response.StatusCode}");
                    }
                    catch (HttpRequestException) { return Say(false, "The server could not be reached"); }
                }
            case ConnectionKinds.Mail:
                if (await catalog.MailAsync(name, ct) is not { } smtp) return Say(false, missing);
                if (!MailAddress.TryCreate(to, out var recipient)) return Say(false, "Enter an e-mail address for the test message");
                using (var message = new MailMessage(new MailAddress(smtp.From), recipient) { Subject = "Runner: test message", Body = "This mail connection works.\n" })
                    try { await mail.SendAsync(smtp, message, ct); return Say(true, "The mail server accepted the message"); }
                    catch (SmtpException e) { return Say(false, "The mail server refused the message: " + e.StatusCode + (e.InnerException is null ? "" : " (" + e.InnerException.GetType().Name + ")")); }
            case ConnectionKinds.Heartbeat:
                if (await catalog.HeartbeatAsync(ct) is not var (url, _)) return Say(false, missing);
                var problem = await life.SendAsync(url, ct);
                return Say(problem is null, problem is null ? "The monitor received the signal" : "It did not work: " + problem);
            default: return Say(false, "There is nothing to test");
        }
    }
}
