using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Runner.Engine.Packaging;
using Runner.Host;

HostModules.RegisterChildRunners();
if (args.Contains("--execute-child")) { Environment.ExitCode = await ChildExecution.RunAsync(); return; }
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
TelemetrySetup.Configure(builder);
builder.Services.AddOptions<OperationOptions>().BindConfiguration("Operations").Validate(o =>
    o.Connections.All(c => c.Value.Provider is "Mssql" or "Postgres" && !string.IsNullOrWhiteSpace(c.Value.ConnectionString)),
    "Configured connections must specify Mssql or Postgres and a connection string").ValidateOnStart();
// Connections of flows, integrations and alerts; more can be entered in the dashboard.
builder.Services.Configure<ConnectorOptions>(builder.Configuration.GetSection("Flows"));
builder.Services.AddSingleton<ConnectionCatalog>(); builder.Services.AddSingleton<IMailSender, SmtpMailSender>();
builder.Services.AddSingleton<AlertRouteStore>(); builder.Services.AddSingleton<AlertSender>(); builder.Services.AddSingleton<LifeSignal>();
foreach (var client in new[] { AlertSender.ClientName, LifeSignal.ClientName, SetupEndpoints.TestClient }) // Their addresses are secrets, so they are neither logged nor followed elsewhere.
    builder.Services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }).RemoveAllLoggers();
builder.Services.AddSingleton<ApplicationCatalog>(); builder.Services.AddSingleton<DatabaseCommands>(); builder.Services.AddSingleton<ApplicationCommands>();
builder.Services.AddOptions<AlertOptions>().BindConfiguration("Alerts").Validate(o => string.IsNullOrEmpty(o.WebhookUrl) ||
    (Uri.TryCreate(o.WebhookUrl, UriKind.Absolute, out var url) && (url.Scheme == "https" ||
        (builder.Environment.IsDevelopment() && url.Scheme == "http" && url.IsLoopback))), "Webhook must be HTTPS (loopback HTTP allowed only in Development)").ValidateOnStart();
builder.Services.AddSingleton<AlertStore>(); builder.Services.AddSingleton<AlertSignals>();
builder.Services.AddHttpClient("runner-alerts").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
builder.Services.AddHostedService<AlertDispatcher>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 128 * 1024);
builder.Services.AddOptions<RunnerOptions>().BindConfiguration("Runner").Validate(o =>
    o.Concurrency is >= 1 and <= 128 && o.PollMilliseconds is >= 100 and <= 60000 && o.BusyPollMilliseconds >= 0 && o.BusyPollMilliseconds <= o.PollMilliseconds &&
    o.LeaseSeconds is >= 10 and <= 3600 && o.HeartbeatSeconds >= 1 && o.HeartbeatSeconds * 3 <= o.LeaseSeconds &&
    o.JobTimeoutSeconds is >= 1 and <= 86400 && o.RetentionDays is >= 1 and <= 3650 &&
    o.MaxIdlePollSeconds is >= 1 and <= 300 && o.NodeHeartbeatSeconds is >= 1 and <= 30 &&
    o.SchedulerSeconds is >= 1 and <= 60 && o.MaintenanceSeconds is >= 30 and <= 86400 &&
    o.MaxPendingJobs is >= 100 and <= 1000000 && o.Queues.Length is > 0 and <= 32 && o.Queues.All(Admission.ValidQueue),
    "Invalid worker bounds: heartbeat must be at most one third of lease.").ValidateOnStart();
var provider = builder.Configuration["Storage:Provider"] ?? "Sqlite";
var connection = builder.Configuration["Storage:ConnectionString"] ?? throw new InvalidOperationException("Storage connection required");
if (!RunnerStorage.IsSupported(provider)) throw new InvalidOperationException("Unsupported storage provider");
if (provider == "Sqlite") Directory.CreateDirectory("data");
builder.Services.AddSingleton<DatabaseMetrics>(); builder.Services.AddSingleton<ClusterClock>();
builder.Services.AddDbContextFactory<RunnerDb>((sp, o) => { RunnerStorage.Configure(o, provider, connection); o.AddInterceptors(sp.GetRequiredService<DatabaseMetrics>()); });
builder.Services.AddSingleton<QueueSignals>(); builder.Services.AddSingleton<NodeRegistry>(); builder.Services.AddSingleton<WorkflowService>();
builder.Services.AddHostedService<ApiClockMaintenance>();
builder.Services.AddSingleton<ReadinessProbe>(); builder.Services.AddSingleton<DashboardCache>();
builder.Services.AddOptions<ExecutionOptions>().BindConfiguration("Execution").Configure(o => o.ExecutorAssembly = System.Reflection.Assembly.GetExecutingAssembly().Location)
    .Validate(o => o.Isolation is "Process" or "InProcess", "Execution:Isolation must be Process or InProcess").ValidateOnStart();
builder.Services.AddSingleton<IsolatedExecutor>();
builder.Services.Configure<PackageOptions>(builder.Configuration.GetSection("Packages"));
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 64 * 1024 * 1024);
builder.Services.AddSingleton<PackageManager>();
builder.Services.AddScoped<PackageJobHandler>();
builder.Services.AddScoped<Runner.Contracts.IJobHandler>(s => s.GetRequiredService<PackageJobHandler>());
HostModules.Register(builder);
builder.Services.AddSingleton<RunMeasures>(); builder.Services.AddSingleton<IHostOperation, RunMeasureOperation>(); builder.Services.AddSingleton<IJobCompletionParticipant, UsualRunParticipant>();
builder.Services.AddSingleton<IHostOperation, RunFactsOperation>(); builder.Services.AddSingleton<IJobCompletionParticipant, RunChangesParticipant>();
builder.Services.AddSingleton<ApplicationRuns>(); builder.Services.AddSingleton<IHostOperation>(s => s.GetRequiredService<ApplicationRuns>()); builder.Services.AddSingleton<IJobCompletionParticipant>(s => s.GetRequiredService<ApplicationRuns>());
builder.Services.AddSingleton<ApplicationTrials>();
builder.Services.AddSingleton<FailureHistoryStore>(); builder.Services.AddSingleton<IJobCompletionParticipant, FailureParticipant>();
builder.Services.AddSingleton<JobStore>(); builder.Services.AddSingleton<HostOperationRegistry>(); builder.Services.AddSingleton<JobExplainer>();
builder.Services.AddSingleton<ScheduleService>(); builder.Services.AddSingleton<FileTriggerService>(); builder.Services.AddSingleton<MaintenanceService>(); builder.Services.AddSingleton<BulkRetryService>();
builder.Services.AddSingleton<IJobStore>(s => s.GetRequiredService<JobStore>());
PluginLoader.AddPlugins(builder.Services, (builder.Configuration.GetSection("Plugins").Get<string[]>() ?? [])
    .Select(p => Path.Combine(AppContext.BaseDirectory, p)));
builder.Services.AddSingleton(sp => { using var scope = sp.CreateScope(); return new HandlerCatalog(scope.ServiceProvider.GetServices<Runner.Contracts.IJobHandler>()); });
builder.Services.AddHostedService<Worker>();
RunnerSecurity.Configure(builder);
builder.Services.AddAntiforgery(o => o.Cookie.SameSite = SameSiteMode.Strict);
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Runner");
if (builder.Configuration["Security:KeyDirectory"] is { Length: > 0 } keyDir)
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyDir));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddTokenBucketLimiter("submission", l => { l.TokenLimit = 120; l.TokensPerPeriod = 60; l.ReplenishmentPeriod = TimeSpan.FromMinutes(1); l.AutoReplenishment = true; l.QueueLimit = 0; });
    // Webhook callers have no session, so their budget is separate from operators' submissions and split by address.
    o.AddPolicy("webhook", http => RateLimitPartition.GetTokenBucketLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "", _ => new TokenBucketRateLimiterOptions
        { TokenLimit = 120, TokensPerPeriod = 60, ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0 }));
    o.AddFixedWindowLimiter("login", l => { l.PermitLimit = 10; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; });
    o.AddFixedWindowLimiter("package-install", l => { l.PermitLimit = 6; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; });
    o.AddFixedWindowLimiter("script-registration", l => { l.PermitLimit = 10; l.Window = TimeSpan.FromMinutes(1); l.QueueLimit = 0; });
});
var app = builder.Build();
if (builder.Configuration["Security:TrustedProxy"] is { Length: > 0 } proxy)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = 1 };
    forwarded.KnownProxies.Clear(); forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
    app.UseForwardedHeaders(forwarded);
}
app.UseExceptionHandler();
var factory = app.Services.GetRequiredService<IDbContextFactory<RunnerDb>>();
if (args.Contains("--schema"))
{
    await using var db = await factory.CreateDbContextAsync();
    Console.WriteLine(db.Database.GenerateCreateScript()); return;
}
if (args.Contains("--upgrade-platform"))
{
    await using var db = await factory.CreateDbContextAsync(); await SchemaUpgrade.ApplyAllAsync(db);
    Console.WriteLine($"Schema verified: core versions 2–7 and 13–20 and modules {string.Join(", ", RunnerModules.All.Select(m => m.Name))} are available."); return;
}
if (args.Contains("--upgrade-concurrency"))
{
    await using var db = await factory.CreateDbContextAsync();
    await SchemaUpgrade.ApplyConcurrencyAsync(db);
    Console.WriteLine("Schema version 5 verified: cluster-wide plugin concurrency is available."); return;
}
if (args.Contains("--upgrade-packages"))
{
    await using var db = await factory.CreateDbContextAsync();
    await SchemaUpgrade.ApplyPackagesAsync(db);
    Console.WriteLine("Schema version 4 verified: plugin package management is available."); return;
}
if (args.Contains("--upgrade-operations"))
{
    await using var db = await factory.CreateDbContextAsync();
    await SchemaUpgrade.ApplyOperationsAsync(db);
    Console.WriteLine("Schema version 3 verified: centralized operations records are available."); return;
}
if (args.Contains("--upgrade-scripting"))
{
    await using var db = await factory.CreateDbContextAsync();
    await SchemaUpgrade.ApplyFunctionsAsync(db);
    Console.WriteLine("Schema version 2 verified: scripting tables and job results are available."); return;
}
if (args.Contains("--initialize") || builder.Configuration.GetValue<bool>("Storage:Initialize"))
{
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
    if (args.Contains("--initialize")) return;
}
var security = app.Services.GetRequiredService<RunnerSecurity>();
var clock = app.Services.GetRequiredService<ClusterClock>();
await clock.SynchronizeAsync(default);
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Headers.TryGetValue("X-Runner-Key", out var value))
    {
        var principal = security.Authenticate(value.ToString());
        if (principal is null) { context.Response.StatusCode = 401; return; }
        context.User = principal;
    }
    if (context.Request.Path.StartsWithSegments("/api") && context.Request.Method is not ("GET" or "HEAD") &&
        context.Request.Headers["X-Runner-Request"] != "1")
    { context.Response.StatusCode = 400; return; }
    await next();
});
app.Use(RunnerSecurity.EnforceAndAuditAsync);
app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/health/ready", async (ReadinessProbe probe, CancellationToken ct) =>
    await probe.ReadyAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));
app.MapGet("/auth/login", () => security.OidcEnabled
    ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, ["OpenIdConnect"]) : Results.NotFound());
app.MapGet("/login", (HttpContext c, IAntiforgery af) =>
{
    var token = af.GetAndStoreTokens(c);
    return Results.Content($"""
    <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>Runner · Sign in</title><link rel="stylesheet" href="/style.css">
    <main class="login"><div class="brand">◈ RUNNER</div><h1>Operations, under control.</h1><p>Enter the operator key configured for this deployment.</p>
    {(security.OidcEnabled ? "<p><a href=\"/auth/login\">Sign in with your organization →</a></p>" : "")}
    <form method="post" action="/login"><input type="hidden" name="{token.FormFieldName}" value="{System.Net.WebUtility.HtmlEncode(token.RequestToken)}"><label>Operator key<input type="password" name="key" required autocomplete="current-password" maxlength="1024"></label><button>Sign in →</button></form></main></html>
    """, "text/html");
});
app.MapPost("/login", async (HttpContext c, IAntiforgery af) =>
{
    try { await af.ValidateRequestAsync(c); } catch (AntiforgeryValidationException) { return Results.BadRequest(); }
    if (!c.Request.HasFormContentType) return Results.BadRequest();
    var form = await c.Request.ReadFormAsync();
    var principal = security.Authenticate(form["key"].ToString());
    if (principal is null) return Results.Unauthorized();
    await c.SignInAsync(principal); return Results.Redirect("/");
}).RequireRateLimiting("login");
app.MapGet("/style.css", () => Results.File(Path.Combine(app.Environment.WebRootPath, "style.css"), "text/css"));
app.MapGet("/app.js", () => Results.File(Path.Combine(app.Environment.WebRootPath, "app.js"), "text/javascript")).RequireAuthorization();
app.MapGet("/setup.js", () => Results.File(Path.Combine(app.Environment.WebRootPath, "setup.js"), "text/javascript")).RequireAuthorization();
app.MapGet("/", () => Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html")).RequireAuthorization();
var api = app.MapGroup("/api").RequireAuthorization();
api.MapOperations();
api.MapPackages();
api.MapPlatform();
api.MapSchedules();
api.MapSetup();
HostModules.Map(app, api);
api.MapPost("/logout", async (HttpContext c) => { await c.SignOutAsync(); return Results.NoContent(); });
api.MapGet("/handlers", (HandlerCatalog c) => c.Types.Keys.Order());
api.MapGet("/stats", async (DashboardCache cache, CancellationToken ct) =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    return await cache.ReadAsync("stats", () => db.Jobs.GroupBy(x => x.State).Select(g => new JobStateCount(g.Key, g.Count())).ToListAsync(ct), ct);
});
api.MapGet("/jobs", async (int? page, JobState? state, string? type, string? queue, string? errorCode, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
{
    var filter = new JobFilter(state, type, queue, errorCode, from, to);
    if (!filter.Valid) return Results.BadRequest(new { error = "Invalid job filter" });
    await using var db = await factory.CreateDbContextAsync(ct);
    var query = filter.Apply(db.Jobs.AsNoTracking());
    return Results.Ok(await query.OrderByDescending(x => x.CreatedUtc).Skip(Math.Clamp(page ?? 0, 0, 10000) * 50).Take(50)
        .Select(x => new { x.Id, x.Type, x.Queue, x.State, x.Attempts, x.MaxAttempts, x.CreatedUtc, x.AvailableUtc, x.FinishedUtc, x.ErrorCode, x.CancellationRequested }).ToListAsync(ct));
});
api.MapGet("/jobs/{id:guid}", async (Guid id, CancellationToken ct) =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    return job is null ? Results.NotFound() : Results.Ok(job);
});
// Why a job is (not) running, in plain English; read-only, so Viewer is enough. Never returns payloads or results.
api.MapGet("/jobs/{id:guid}/why", async (Guid id, JobExplainer explainer, CancellationToken ct) =>
    await explainer.ExplainAsync(id, ct) is { } why ? Results.Ok(why) : Results.NotFound());
// What helped against a failure, for whoever sees the same one next time. The text is not part of the audit record.
api.MapPost("/jobs/{id:guid}/solution", async (Guid id, SolveFailure input, FailureHistoryStore failures, HttpContext http, CancellationToken ct) =>
{
    http.Items["RunnerAudit"] = new { job = id, action = "solution" };
    if (input.Text?.Trim() is not { Length: > 0 and <= ScheduleFailure.MaxSolution } text || text.Any(x => char.IsControl(x) && x is not ('\n' or '\r' or '\t'))) return Results.BadRequest(new { error = $"Write what helped, at most {ScheduleFailure.MaxSolution} characters" });
    return await failures.SolveAsync(id, text, http.User.Identity?.Name ?? "unknown", clock.UtcNow, ct) ? Results.Ok(new { saved = true }) : Results.Conflict(new { error = "Runner has no failure of a schedule for this job" });
});
api.MapPost("/jobs", async (SubmitJob input, HandlerCatalog catalog, PackageManager packages, CancellationToken ct) =>
{
    if (!JobInput.Valid(input.Type, input.Payload, catalog) || input.MaxAttempts is < 1 or > 20 || input.IdempotencyKey?.Length > 160 ||
        input.Priority is < -10 or > 10 || !Admission.ValidQueue(input.Queue) || input.DelaySeconds is < 0 or > 31536000 || Admission.ReservedKey(input.IdempotencyKey) || !SharedResource.Valid(input.Resource))
        return Results.BadRequest(new { error = "Invalid handler, payload, attempt limit, delay or idempotency key" });
    if (!TimeZoneInfo.TryFindSystemTimeZoneById(input.TimeZoneId ?? "UTC", out var zone)) return Results.BadRequest(new { error = "Unknown time zone" });
    await using var db = await factory.CreateDbContextAsync(ct);
    if (await HostModules.PayloadErrorAsync(app.Services, input.Type, input.Payload, db, ct) is { } moduleError) return Results.BadRequest(new { error = moduleError });
    PluginRequest? plugin = null;
    try { if (input.Type == PackageJobHandler.JobType) plugin = await packages.PinAsync(input.Payload, ct); }
    catch (PackageException e) { return Results.BadRequest(new { error = e.Message }); }
    var normalizedPayload = plugin is null ? input.Payload.GetRawText() : JsonSerializer.Serialize(plugin, JsonSerializerOptions.Web);
    if (RunDates.Any(normalizedPayload)) normalizedPayload = RunDates.Resolve(normalizedPayload, CalendarSchedule.LocalDate(clock.UtcNow, zone));
    var key = string.IsNullOrWhiteSpace(input.IdempotencyKey) ? null : input.IdempotencyKey;
    if (key is not null && await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct) is { } existing)
        return existing.Type == input.Type && existing.Payload == normalizedPayload ? Results.Ok(existing) : Results.Conflict(new { error = "Key already used with a different job" });
    var job = new Job { CreatedUtc = clock.UtcNow, Type = input.Type, Payload = normalizedPayload, PackageId = plugin?.PackageId, PackageVersion = plugin?.Version, MaxAttempts = input.MaxAttempts,
        AvailableUtc = clock.UtcNow.AddSeconds(input.DelaySeconds), IdempotencyKey = key, Queue = input.Queue, Priority = input.Priority, Resource = input.Resource };
    Admission.SetOrder(job);
    if (key is null && PlainJobCommands.Supported(db))
        // Admission lock, capacity check and insert in one round trip; same lock order as the EF path below.
        return await PlainJobCommands.EnqueueAsync(db, job, app.Configuration.GetValue("Runner:MaxPendingJobs", 100000), ct)
            ? Results.Created($"/api/jobs/{job.Id}", job) : Results.Conflict(new { error = "Outstanding job capacity reached" });
    await using var admission = await db.Database.BeginTransactionAsync(ct);
    await Admission.LockAsync(db, ct);
    if (key is not null && await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct) is { } peer)
        return peer.Type == input.Type && peer.Payload == normalizedPayload ? Results.Ok(peer) : Results.Conflict();
    if (!await Admission.HasCapacityAsync(db, 1, app.Configuration.GetValue("Runner:MaxPendingJobs", 100000), ct))
        return Results.Conflict(new { error = "Outstanding job capacity reached" });
    db.Jobs.Add(job);
    try { await db.SaveChangesAsync(ct); await admission.CommitAsync(ct); }
    catch (DbUpdateException) when (key is not null)
    {
        await admission.RollbackAsync(ct);
        db.ChangeTracker.Clear();
        var winner = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
        if (winner is null) throw;
        return winner.Type == job.Type && winner.Payload == job.Payload ? Results.Ok(winner) : Results.Conflict();
    }
    return Results.Created($"/api/jobs/{job.Id}", job);
}).RequireRateLimiting("submission");
api.MapPost("/jobs/bulk-retry", async (JobFilter filter, BulkRetryService bulk, HttpContext http, CancellationToken ct) =>
{
    if (!filter.Valid || filter.State is not (JobState.DeadLetter or JobState.Cancelled)) return Results.BadRequest(new { error = "Choose DeadLetter or Cancelled and a valid filter" });
    http.Items["RunnerAudit"] = new { action = "bulk-retry", filter };
    var result = await bulk.RetryAsync(filter, clock.UtcNow, ct);
    http.Items["RunnerAudit"] = new { action = "bulk-retry", filter, result.Processed };
    return Results.Ok(result);
}).RequireRateLimiting("submission");
api.MapPost("/jobs/{id:guid}/cancel", async (Guid id, CancellationToken ct) =>
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var n = await db.Jobs.Where(x => x.Id == id && (x.State == JobState.Pending || x.State == JobState.Running || x.State == JobState.Blocked))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CancellationRequested, true), ct);
    return n == 1 ? Results.Accepted() : Results.Conflict();
});
api.MapPost("/jobs/{id:guid}/retry", async (Guid id, BulkRetryService retries, CancellationToken ct) =>
    await retries.RetryAsync(id, null, clock.UtcNow, ct) ? Results.Accepted() : Results.Conflict());
// Resolve at startup to fail early on missing handlers or duplicate job type names.
_ = app.Services.GetRequiredService<HandlerCatalog>();
await app.RunAsync();

public sealed record SolveFailure(string? Text);
public sealed record SubmitJob(string Type, JsonElement Payload, string? IdempotencyKey = null, int MaxAttempts = 5, int DelaySeconds = 0, string Queue = "default", int Priority = 0, string? TimeZoneId = null, string? Resource = null);

public sealed record JobStateCount(JobState State, int Count);
