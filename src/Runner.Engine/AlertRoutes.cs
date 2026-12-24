using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
namespace Runner.Engine;

/// <summary>A recipient of alerts set up in the dashboard. A Teams address is a secret and stored encrypted in <see cref="SecretCipher"/>.</summary>
public sealed class AlertRoute
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "{}";
    public string? SecretCipher { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>When it was set up, or last switched on. Older alerts are not sent to it.</summary>
    public DateTime CreatedUtc { get; set; }
    /// <summary>When the next daily summary is due; null without one.</summary>
    public DateTime? NextSummaryUtc { get; set; }
    public int Revision { get; set; }
}

/// <param name="Kind"><c>Mail</c> or <c>Teams</c>.</param>
/// <param name="Connection">Mail connection used to send.</param>
/// <param name="Schedules">Only alerts of these schedules; empty means every job and schedule.</param>
/// <param name="QuietMinutes">After a message, further alerts of the same schedule and kind are only counted for this long.</param>
/// <param name="DashboardUrl">Address of the dashboard for the link in messages.</param>
/// <param name="Summary">Local time (<c>HH:mm</c>) of a daily summary; null for none.</param>
public sealed record AlertRouteDefinition(string Kind, string[]? Recipients = null, string? Connection = null, Guid[]? Schedules = null,
    bool Failed = true, bool Missed = true, bool Unusual = true, int QuietMinutes = 15, string? DashboardUrl = null, string? Summary = null, string? TimeZoneId = null);

/// <summary>One alert for one recipient. Delivery is at least once: a crash after sending repeats the message.</summary>
public sealed class AlertDelivery
{
    /// <summary><see cref="Quiet"/>: not sent because the recipient was told about the same thing a moment ago.</summary>
    public const string Pending = "Pending", Sending = "Sending", Delivered = "Delivered", Parked = "Parked", Quiet = "Quiet";
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AlertId { get; set; }
    public Guid RouteId { get; set; }
    public string GroupKey { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string State { get; set; } = Pending;
    public int Attempts { get; set; }
    public DateTime NextUtc { get; set; }
    public Guid? Token { get; set; }
    public DateTime? LeaseUtc { get; set; }
    /// <summary>Alerts of the same group that were not sent before this one.</summary>
    public int Similar { get; set; }
    public string? Error { get; set; }
}

public sealed record AlertMessage(string Title, IReadOnlyList<(string Name, string Value)> Facts, string? Link);
public sealed record AlertRouteView(Guid Id, string Name, AlertRouteDefinition Definition, bool Enabled, bool HasAddress, bool Readable, int Revision, string? LastState, DateTime? LastUtc, string? LastError);

/// <summary>Set-up of recipients, and the hand-over of alerts to them. All decisions are conditional database writes, so any node may act.</summary>
public sealed class AlertRouteStore(IDbContextFactory<RunnerDb> factory, IDataProtectionProvider protection)
{
    public const int MaxRoutes = 50, MaxAttempts = 8, LeaseSeconds = 90;

    private IDataProtector Protector(Guid id) => protection.CreateProtector("Runner.AlertRoutes.v1", id.ToString("N"));
    public static AlertRouteDefinition Read(AlertRoute route) => JsonSerializer.Deserialize<AlertRouteDefinition>(route.DefinitionJson, JsonSerializerOptions.Web)!;
    /// <summary>The Teams address, or null when there is none or this server cannot decrypt it.</summary>
    public string? Address(AlertRoute route) { try { return route.SecretCipher is null ? null : Protector(route.Id).Unprotect(route.SecretCipher); } catch (CryptographicException) { return null; } }

    public async Task<List<AlertRouteView>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var result = new List<AlertRouteView>();
        foreach (var route in await db.AlertRoutes.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id).Take(MaxRoutes).ToListAsync(ct))
        {
            var last = await db.AlertDeliveries.AsNoTracking().Where(x => x.RouteId == route.Id && x.State != AlertDelivery.Quiet).OrderByDescending(x => x.CreatedUtc).FirstOrDefaultAsync(ct);
            result.Add(new(route.Id, route.Name, Read(route), route.Enabled, route.SecretCipher is not null, route.SecretCipher is null || Address(route) is not null, route.Revision, last?.State, last?.CreatedUtc, last?.Error));
        }
        return result;
    }

    public async Task<AlertRoute?> FindAsync(Guid id, CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); return await db.AlertRoutes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct); }

    /// <param name="address">A new Teams address; null keeps the stored one.</param>
    /// <exception cref="ArgumentException">The input is not valid; the message is for the operator.</exception>
    public async Task<ConnectionChange> SaveAsync(Guid id, string name, AlertRouteDefinition x, string? address, bool enabled, int revision, DateTime now, CancellationToken ct)
    {
        static void Need(bool valid, string message) { if (!valid) throw new ArgumentException(message); }
        Need(name is { Length: >= 1 and <= 120 } && !name.Any(char.IsControl), "Enter a name of at most 120 characters");
        Need(x.Failed || x.Missed || x.Unusual || x.Summary is not null, "Choose at least one kind of message");
        Need(x.Summary is null || (DailySummary.Time(x) is not null && x.TimeZoneId is { Length: <= 120 } && TimeZoneInfo.TryFindSystemTimeZoneById(x.TimeZoneId, out _)), "Choose the time and the time zone of the daily summary");
        Need(x.QuietMinutes is >= 0 and <= 1440, "The pause between messages must be between 0 and 1440 minutes");
        Need((x.Schedules?.Length ?? 0) <= 100, "At most 100 schedules can be chosen. Choose all instead");
        Need(x.DashboardUrl is null || (Uri.TryCreate(x.DashboardUrl, UriKind.Absolute, out var dashboard) && dashboard.Scheme is "https" or "http" && x.DashboardUrl.Length <= 300), "The dashboard address is not valid");
        await using var db = await factory.CreateDbContextAsync(ct);
        var current = await db.AlertRoutes.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (current is null ? revision != 0 : current.Revision != revision) return ConnectionChange.Conflict;
        string? cipher = null;
        if (x.Kind == "Mail")
        {
            Need(x.Recipients is { Length: >= 1 and <= 20 } && x.Recipients.All(r => MailAddress.TryCreate(r, out _) && r.Length <= 254), "Enter one to 20 valid e-mail addresses");
            Need(!string.IsNullOrEmpty(x.Connection), "Choose a mail connection");
        }
        else
        {
            Need(x.Kind == "Teams" && x.Recipients is null or [] && x.Connection is null, "Choose e-mail or Teams");
            // Workflow addresses carry their own signature, so whoever knows one can post to the channel.
            Need(address is null ? current?.SecretCipher is not null : address.Length <= 2000 && Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme == "https", "Paste the address of the Teams workflow; it starts with https://");
            cipher = address is null ? current!.SecretCipher : Protector(id).Protect(address);
        }
        var json = JsonSerializer.Serialize(x, JsonSerializerOptions.Web);
        // A recipient that is switched on again is not sent what happened in the meantime.
        var summary = enabled ? DailySummary.Next(x, now) : null;
        var since = current is null || (enabled && !current.Enabled) ? now : current.CreatedUtc;
        if (current is not null)
            return await db.AlertRoutes.Where(r => r.Id == id && r.Revision == revision).ExecuteUpdateAsync(s => s.SetProperty(r => r.Name, name).SetProperty(r => r.DefinitionJson, json)
                .SetProperty(r => r.SecretCipher, cipher).SetProperty(r => r.Enabled, enabled).SetProperty(r => r.CreatedUtc, since).SetProperty(r => r.NextSummaryUtc, summary).SetProperty(r => r.Revision, r => r.Revision + 1), ct) == 1 ? ConnectionChange.Done : ConnectionChange.Conflict;
        if (await db.AlertRoutes.CountAsync(ct) >= MaxRoutes) return ConnectionChange.Full;
        db.AlertRoutes.Add(new AlertRoute { Id = id, Name = name, DefinitionJson = json, SecretCipher = cipher, Enabled = enabled, CreatedUtc = now, NextSummaryUtc = summary, Revision = 1 });
        await db.SaveChangesAsync(ct);
        return ConnectionChange.Done;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.AlertRoutes.Where(x => x.Id == id).ExecuteDeleteAsync(ct) == 0) return false;
        await db.AlertDeliveries.Where(x => x.RouteId == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct); return true;
    }

    /// <summary>
    /// Hands new alerts to the matching recipients. Marking the alert and adding its deliveries commit together, so each
    /// alert reaches each recipient's list exactly once. Alerts from before a recipient was set up are not sent to it.
    /// </summary>
    /// <returns>True when more alerts may be waiting.</returns>
    public async Task<bool> RouteAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var routes = (await db.AlertRoutes.AsNoTracking().Where(x => x.Enabled).OrderBy(x => x.Id).Take(MaxRoutes).ToListAsync(ct)).Select(x => (Route: x, Definition: Read(x))).ToList();
        if (routes.Count == 0) return false;
        // Moving the time and adding the delivery commit together. After a longer stop there is one summary, not one for each day.
        foreach (var (route, definition) in routes.Where(x => x.Route.NextSummaryUtc <= now))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var next = DailySummary.Next(definition, now); var day = CalendarSchedule.LocalDate(now, DailySummary.Zone(definition));
            if (await db.AlertRoutes.Where(x => x.Id == route.Id && x.Enabled && x.Revision == route.Revision && x.NextSummaryUtc == route.NextSummaryUtc).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextSummaryUtc, next), ct) == 0) continue;
            db.AlertDeliveries.Add(new AlertDelivery { AlertId = Guid.NewGuid(), RouteId = route.Id, GroupKey = DailySummary.GroupPrefix + day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), CreatedUtc = now, NextUtc = now });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        var alerts = await db.Alerts.AsNoTracking().Where(x => !x.Routed).OrderBy(x => x.CreatedUtc).Take(100).ToListAsync(ct);
        foreach (var alert in alerts)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (await db.Alerts.Where(x => x.Id == alert.Id && !x.Routed).ExecuteUpdateAsync(s => s.SetProperty(x => x.Routed, true), ct) == 0) continue;
            if (routes.Any(x => x.Route.CreatedUtc <= alert.CreatedUtc))
            {
                var schedule = alert.ScheduleId ?? await ScheduleOfAsync(db, alert, ct);
                var group = $"{schedule?.ToString("N") ?? alert.JobType}:{Category(alert)}";
                foreach (var (route, definition) in routes.Where(x => x.Route.CreatedUtc <= alert.CreatedUtc && Wants(x.Definition, alert, schedule)))
                {
                    var last = await db.AlertDeliveries.AsNoTracking().Where(x => x.RouteId == route.Id && x.GroupKey == group && x.State != AlertDelivery.Quiet).OrderByDescending(x => x.CreatedUtc).Select(x => (DateTime?)x.CreatedUtc).FirstOrDefaultAsync(ct);
                    var quiet = last > now.AddMinutes(-definition.QuietMinutes);
                    var similar = quiet || last is null ? 0 : await db.AlertDeliveries.CountAsync(x => x.RouteId == route.Id && x.GroupKey == group && x.State == AlertDelivery.Quiet && x.CreatedUtc >= last, ct);
                    db.AlertDeliveries.Add(new AlertDelivery { AlertId = alert.Id, RouteId = route.Id, GroupKey = group, CreatedUtc = now, NextUtc = now, State = quiet ? AlertDelivery.Quiet : AlertDelivery.Pending, Similar = similar });
                }
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return alerts.Count == 100;
    }

    private static Task<Guid?> ScheduleOfAsync(RunnerDb db, JobAlert alert, CancellationToken ct) => db.ScheduleRuns.Where(x => x.JobId == alert.JobId).Select(x => (Guid?)x.ScheduleId).FirstOrDefaultAsync(ct);
    private static string Category(JobAlert alert) => alert.ErrorCode switch { ScheduleService.MissedCode => "missed", UsualRuns.Code => "unusual", RunForecast.Code => "late", ApplicationRuns.PreviousCode => "previous", _ => "failed" };
    private static bool Wants(AlertRouteDefinition x, JobAlert alert, Guid? schedule) =>
        Category(alert) switch { "missed" or "late" => x.Missed, "unusual" => x.Unusual, _ => x.Failed } && (x.Schedules is null or [] || (schedule is { } id && x.Schedules.Contains(id)));

    public async Task<(AlertDelivery Delivery, AlertRoute Route, AlertMessage Message)?> ClaimAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var due = await db.AlertDeliveries.AsNoTracking().Where(x => (x.State == AlertDelivery.Pending && x.NextUtc <= now) || (x.State == AlertDelivery.Sending && x.LeaseUtc <= now)).OrderBy(x => x.NextUtc).Take(16).ToListAsync(ct);
        foreach (var delivery in due)
        {
            var token = Guid.NewGuid(); var spent = delivery.Attempts >= MaxAttempts;
            if (await db.AlertDeliveries.Where(x => x.Id == delivery.Id && x.State == delivery.State && x.Token == delivery.Token && x.Attempts == delivery.Attempts).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.State, spent ? AlertDelivery.Parked : AlertDelivery.Sending).SetProperty(x => x.Token, spent ? null : token)
                .SetProperty(x => x.LeaseUtc, spent ? null : now.AddSeconds(LeaseSeconds)).SetProperty(x => x.Attempts, x => spent ? x.Attempts : x.Attempts + 1), ct) == 0 || spent) continue;
            delivery.Token = token; delivery.Attempts++;
            var route = await db.AlertRoutes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == delivery.RouteId, ct);
            if (route is { Enabled: true } && delivery.GroupKey.StartsWith(DailySummary.GroupPrefix, StringComparison.Ordinal))
                return (delivery, route, await DailySummary.ComposeAsync(db, Read(route), DateOnly.ParseExact(delivery.GroupKey[DailySummary.GroupPrefix.Length..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), now, ct));
            var alert = await db.Alerts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == delivery.AlertId, ct);
            if (route is not { Enabled: true } || alert is null) { await FinishAsync(delivery, "no longer wanted", true, now, ct); continue; }
            var id = alert.ScheduleId ?? await ScheduleOfAsync(db, alert, ct);
            var schedule = id is null ? null : await db.Schedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            var changes = alert.JobId == Guid.Empty ? null : await db.RunDifferences.AsNoTracking().SingleOrDefaultAsync(x => x.JobId == alert.JobId, ct) is { } found ? RunChanges.From(found) : null;
            return (delivery, route, Compose(alert, schedule, delivery.Similar, Read(route).DashboardUrl, changes, alert.JobId == Guid.Empty ? null : await FailureHistoryStore.ReadAsync(db, alert.JobId, now, ct)));
        }
        return null;
    }

    /// <summary>The summary a recipient would get now.</summary>
    public async Task<AlertMessage> SummaryAsync(AlertRoute route, DateTime now, CancellationToken ct)
    { await using var db = await factory.CreateDbContextAsync(ct); var definition = Read(route); return await DailySummary.ComposeAsync(db, definition, CalendarSchedule.LocalDate(now, DailySummary.Zone(definition)), now, ct); }

    /// <param name="problem">What went wrong, or null when the message was sent.</param>
    /// <param name="final">Trying again cannot help.</param>
    public async Task<bool> FinishAsync(AlertDelivery delivery, string? problem, bool final, DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var state = problem is null ? AlertDelivery.Delivered : final || delivery.Attempts >= MaxAttempts ? AlertDelivery.Parked : AlertDelivery.Pending;
        return await db.AlertDeliveries.Where(x => x.Id == delivery.Id && x.State == AlertDelivery.Sending && x.Token == delivery.Token && x.LeaseUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.Error, problem).SetProperty(x => x.NextUtc, now.AddSeconds(Math.Min(3600, Math.Pow(2, delivery.Attempts) * 5)))
                .SetProperty(x => x.Token, (Guid?)null).SetProperty(x => x.LeaseUtc, (DateTime?)null), ct) == 1;
    }

    /// <summary>Names and codes only: payloads, results and log lines can hold secrets and stay in Runner.</summary>
    public static AlertMessage Compose(JobAlert alert, Schedule? schedule, int similar, string? dashboard, RunChanges? changes = null, FailureHistory? history = null)
    {
        var name = string.Concat((schedule?.Name ?? alert.JobType).Select(x => char.IsControl(x) ? ' ' : x));
        var zone = schedule is not null && TimeZoneInfo.TryFindSystemTimeZoneById(schedule.TimeZoneId, out var found) ? found : TimeZoneInfo.Utc;
        string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        List<(string, string)> facts =
        [
            ("What happened", Category(alert) switch
            {
                "missed" => "It had not finished successfully by its deadline" + (alert.JobId == Guid.Empty ? "; it was not started" : ""),
                "late" => "The result will probably not be there in time",
                "previous" => "The new version of the program failed, so its last working version did the work",
                "unusual" => "It succeeded, but this run differs from the usual ones",
                _ => "It failed and is not tried again. Reason: " + alert.ErrorCode switch
                {
                    "start_disk_full" => "there is not enough free disk space, so the program was not started",
                    "start_folder_missing" => "a folder it needs cannot be reached, so the program was not started",
                    "start_database_unreachable" => "a database it needs did not answer, so the program was not started",
                    var code => code
                }
            }),
            .. alert.Detail is { } detail ? new[] { ("Details", detail) } : [],
            ("When", $"{Local(alert.CreatedUtc)} ({zone.Id})"),
            ("Job type", alert.JobType)
        ];
        if (changes is not null && Category(alert) == "failed")
        {
            facts.Add(("Last success", Local(changes.SinceUtc)));
            facts.Add(("Changed since then", changes.Items.Count == 0 ? "Nothing that Runner can see" : string.Join("; ", changes.Items)));
        }
        if (history is not null && Category(alert) == "failed")
        {
            facts.Add(("Seen before", history.Text));
            if (history.Solution is { } solution) facts.Add(("What helped", $"{string.Concat(solution.Select(x => char.IsControl(x) ? ' ' : x))} ({history.SolvedBy}, {Local(history.SolvedUtc!.Value)})"));
        }
        if (alert.JobId != Guid.Empty) facts.Add(("Job", alert.JobId.ToString()));
        if (similar > 0) facts.Add(("Similar alerts", $"{similar} more since the last message"));
        return new(Category(alert) switch { "missed" => $"{name} missed its deadline", "unusual" => $"{name}: unusual run", "late" => $"{name} will be late", "previous" => $"{name} ran with its previous version", _ => $"{name} failed" }, facts,
            dashboard is null ? null : dashboard.TrimEnd('/') + (alert.JobId == Guid.Empty ? "/#schedules" : "/?job=" + alert.JobId));
    }
}

/// <summary>Sends one message to one recipient.</summary>
public sealed class AlertSender(AlertRouteStore routes, ConnectionCatalog connections, IMailSender mail, IHttpClientFactory clients)
{
    public const string ClientName = "runner-alert-routes";

    /// <returns>What went wrong, for the dashboard, or null. Never contains an address or a password.</returns>
    public async Task<string?> SendAsync(AlertRoute route, AlertMessage message, string id, CancellationToken ct)
    {
        var definition = AlertRouteStore.Read(route);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return definition.Kind == "Mail" ? await MailAsync(definition, message, id, timeout.Token) : await TeamsAsync(route, message, id, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "No answer within 30 seconds"; }
        catch (HttpRequestException) { return "Teams could not be reached"; }
        catch (SmtpException e) { return "The mail server refused the message: " + e.StatusCode; }
        catch (JobExecutionException e) { return e.Code; }
    }

    private async Task<string?> MailAsync(AlertRouteDefinition definition, AlertMessage message, string id, CancellationToken ct)
    {
        if (await connections.MailAsync(definition.Connection!, ct) is not { } connection) return $"The mail connection {definition.Connection} is missing or cannot be read";
        using var text = new MailMessage { From = new MailAddress(connection.From), Subject = "Runner: " + message.Title,
            Body = string.Join("\n", message.Facts.Select(x => $"{x.Name}: {x.Value}")) + (message.Link is null ? "" : "\n\n" + message.Link) + "\n" };
        foreach (var to in definition.Recipients!) text.To.Add(new MailAddress(to));
        text.Headers.Add("X-Runner-Alert-Id", id); // Lets a receiver recognize a repeated message.
        await mail.SendAsync(connection, text, ct);
        return null;
    }

    private async Task<string?> TeamsAsync(AlertRoute route, AlertMessage message, string id, CancellationToken ct)
    {
        if (routes.Address(route) is not { } address) return "The Teams address cannot be read on this server. Enter it again";
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = JsonContent.Create(Card(message)) };
        request.Headers.Add("X-Runner-Alert-Id", id);
        using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.IsSuccessStatusCode ? null : response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone
            ? $"Teams no longer accepts this address (status {(int)response.StatusCode}). Create the workflow again" : "Teams answered with status " + (int)response.StatusCode;
    }

    /// <summary>The message format of the Teams workflow "Post to a channel when a webhook request is received".</summary>
    public static JsonElement Card(AlertMessage message) => JsonSerializer.SerializeToElement(new
    {
        type = "message",
        attachments = new[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = new Dictionary<string, object>
        {
            ["type"] = "AdaptiveCard", ["version"] = "1.4", ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["body"] = new object[]
            {
                new { type = "TextBlock", text = message.Title, size = "Medium", weight = "Bolder", wrap = true },
                new { type = "FactSet", facts = message.Facts.Select(x => new { title = x.Name, value = x.Value }).ToArray() }
            },
            ["actions"] = message.Link is null ? [] : new object[] { new { type = "Action.OpenUrl", title = "Open in Runner", url = message.Link } }
        } } }
    });
}
