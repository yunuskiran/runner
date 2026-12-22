using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>Logic Apps-style flows as an optional Runner module: its own table, schema version, handler, validator and API.</summary>
public sealed class FlowsModule : IRunnerModule
{
    public const int SchemaVersion = 8;
    public string Name => "flows";
    public string Title => "Flows";
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) => services.AddRunnerFlows(configuration);
    public void MapEndpoints(RouteGroupBuilder api) { api.MapFlows(); api.MapFlowRuns(); }
    public void MapPublicEndpoints(IEndpointRouteBuilder app) => app.MapFlowWebhooks();
    public IReadOnlyList<string> AdminWritePrefixes => ["/api/flows"];
    public ModuleDashboard Dashboard => new(typeof(FlowsModule).Assembly, "Runner.Flows.flows.js");
    public void ConfigureModel(ModelBuilder builder)
    {
        var flow = builder.Entity<FlowRecord>();
        flow.ToTable("Flows");
        flow.HasIndex(x => new { x.Name, x.Version }).IsUnique();
        flow.Property(x => x.Name).HasMaxLength(120);
        flow.Property(x => x.DefinitionHash).HasMaxLength(64);
        var signal = builder.Entity<FlowSignal>();
        signal.ToTable("FlowSignals");
        signal.HasIndex(x => new { x.JobId, x.Name }).IsUnique();
        signal.HasOne<Job>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        signal.Property(x => x.Name).HasMaxLength(64);
        signal.Property(x => x.By).HasMaxLength(200);
    }
    public IReadOnlyList<ModuleUpgrade> Upgrades { get; } =
    [
        new(SchemaVersion, "Flows", typeof(FlowsModule).Assembly, "Runner.Flows.Migrations.008-flows",
            async (db, ct) => await db.Set<FlowRecord>().AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct)),
        new(12, "FlowSignals", typeof(FlowsModule).Assembly, "Runner.Flows.Migrations.012-flow-signals",
            async (db, ct) => await db.Set<FlowSignal>().AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct))
    ];
}

public sealed class FlowPayloadValidator(FlowConnectors connectors, IOptions<OperationOptions> operations, HostOperationRegistry? host = null) : IJobPayloadValidator
{
    public bool Handles(string type) => type == FlowJobHandler.JobType;

    public async Task<string?> ValidateAsync(string type, JsonElement payload, RunnerDb db, CancellationToken ct)
    {
        FlowRunRequest? request;
        try { request = payload.Deserialize<FlowRunRequest>(JsonSerializerOptions.Web); }
        catch (JsonException) { return "Flow payload must be {\"flow\":name,\"version\":n,\"input\":{...}}"; }
        if (request?.Parent is not null || payload.TryGetProperty("parent", out _)) return "'parent' is set by Runner for child flows only";
        return request is null ? "Flow payload needs a flow name and a pinned version" : await CheckAsync(request, db, ct);
    }

    /// <summary>Shared by every way to start a run: the pinned version must exist, be enabled and have its resources here.</summary>
    public async Task<string?> CheckAsync(FlowRunRequest request, RunnerDb db, CancellationToken ct)
    {
        if (request.Flow is null || !FlowParser.FlowName().IsMatch(request.Flow) || request.Version < 1) return "Flow payload needs a flow name and a pinned version";
        if (request.Input.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)) return "Flow input must be a JSON object";
        var record = await db.Set<FlowRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Flow && x.Version == request.Version, ct);
        if (record is null || !record.Enabled) return "Unknown or disabled flow version";
        return MissingResources(FlowParser.Parse(record.DefinitionJson).Actions, connectors, operations.Value, host).FirstOrDefault();
    }

    /// <summary>Reports actions whose named connector resource is not configured on this host (or whose module is off).</summary>
    public static IEnumerable<string> MissingResources(IEnumerable<FlowAction> actions, FlowConnectors connectors, OperationOptions operations, HostOperationRegistry? host = null)
    {
        foreach (var action in actions)
        {
            if (action.Type == "dbqueue")
            {
                if (host is null || !host.Has("dbqueue." + action.Settings["operation"]!.GetValue<string>())) yield return "DbQueue module is not enabled";
                continue;
            }
            var name = action.Settings["connection"]?.GetValue<string>() ?? "";
            var ok = action.Type switch
            {
                "http" => connectors.HasHttp(name),
                "mail" => connectors.HasSmtp(name),
                "database" => operations.Connections.ContainsKey(name),
                _ => true
            };
            if (!ok) yield return $"Action '{action.Name}' uses unknown {action.Type} connection '{name}'";
            foreach (var nested in MissingResources(action.Nested, connectors, operations, host)) yield return nested;
        }
    }
}

public sealed record RegisterFlow(string Name, int Version, JsonElement Definition);
public sealed record ToggleFlow(bool Enabled);

public static class FlowsRegistration
{
    public static IServiceCollection AddRunnerFlows(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddFlowConnectors(configuration);
        services.AddSingleton<FlowRunner>();
        services.AddScoped<FlowJobHandler>();
        services.AddScoped<IJobHandler>(s => s.GetRequiredService<FlowJobHandler>());
        services.AddSingleton<FlowPayloadValidator>(); services.AddSingleton<IJobPayloadValidator>(s => s.GetRequiredService<FlowPayloadValidator>());
        services.AddSingleton<FlowSignals>(); services.AddSingleton<FlowLauncher>(); services.AddSingleton<IJobCompletionParticipant, FlowChildParticipant>();
        return services;
    }

    /// <summary>Named HTTP/SMTP connections shared by flows and data integration; safe to call more than once.</summary>
    public static IServiceCollection AddFlowConnectors(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(x => x.ServiceType == typeof(FlowConnectors))) return services;
        services.Configure<FlowOptions>(configuration.GetSection("Flows"));
        // Redirects are not followed: a connection's base address is the only host a flow can reach.
        services.AddHttpClient(FlowConnectors.HttpClientName).ConfigurePrimaryHttpMessageHandler(() =>
            new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddSingleton<IFlowMailSender, SmtpMailSender>();
        services.AddSingleton<FlowConnectors>();
        return services;
    }

    /// <summary>Starting and signalling runs. Outside <c>/api/flows</c> because writes there need Admin; these need Operator.</summary>
    public static void MapFlowRuns(this RouteGroupBuilder api)
    {
        var runs = api.MapGroup("/flow-runs");
        runs.MapPost("/{name}/{version:int}", async (string name, int version, FlowLauncher launcher, HttpContext http, CancellationToken ct) =>
        {
            http.Items["RunnerAudit"] = new { flow = name.Length <= 120 ? name : null, version };
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            if (key.Length > 160 || new[] { "schedule:", FlowLauncher.ChildPrefix, FlowLauncher.HookPrefix }.Any(x => key.StartsWith(x, StringComparison.Ordinal))) return Results.BadRequest(new { error = "Invalid idempotency key" });
            if (await FlowWebhooks.ReadBodyAsync(http, 65536, ct) is not { } body || !FlowWebhooks.TryParseInput(body, out var input)) return Results.BadRequest(new { error = "The body is the flow input: a JSON object of at most 64 KiB" });
            var launch = await launcher.EnqueueAsync(name, version, input, key.Length == 0 ? null : key, null, 5, ct);
            return launch.Job is { } job ? Results.Created($"/api/jobs/{job.Id}", new { id = job.Id })
                : launch.Conflict ? Results.Conflict(new { error = launch.Error }) : Results.BadRequest(new { error = launch.Error });
        }).RequireRateLimiting("submission");
        runs.MapGet("/{jobId:guid}/waits", async (Guid jobId, FlowSignals signals, CancellationToken ct) =>
            await signals.WaitsAsync(jobId, ct) is { } waits ? Results.Ok(waits) : Results.NotFound());
        runs.MapPost("/{jobId:guid}/signals/{name}", async (Guid jobId, string name, FlowSignals signals, HttpContext http, CancellationToken ct) =>
        {
            if (!FlowParser.ActionName().IsMatch(name)) return Results.BadRequest(new { error = "Invalid signal name" });
            http.Items["RunnerAudit"] = new { job = jobId, signal = name };
            if (await FlowWebhooks.ReadBodyAsync(http, FlowSignals.MaxPayloadBytes, ct) is not { } body || !FlowWebhooks.TryParseInput(body, out var payload)) return Results.BadRequest(new { error = "The signal payload must be a JSON object of at most 16 KiB" });
            return await signals.SendAsync(jobId, name, payload?.ToJsonString() ?? "{}", http.User.Identity?.Name ?? "", ct) switch
            {
                FlowSignalResult.Accepted => Results.Accepted(),
                FlowSignalResult.UnknownRun => Results.NotFound(),
                FlowSignalResult.UnknownSignal => Results.BadRequest(new { error = "This flow does not wait for that signal" }),
                FlowSignalResult.TooLarge => Results.BadRequest(new { error = "The signal payload must be a JSON object of at most 16 KiB" }),
                FlowSignalResult.Finished => Results.Conflict(new { error = "The run has finished" }),
                _ => Results.Conflict(new { error = "This signal was already sent" })
            };
        });
    }

    /// <summary>Definition writes are Admin-only (they carry SQL text); running a flow is an ordinary Operator job submission.</summary>
    public static void MapFlows(this RouteGroupBuilder api)
    {
        var flows = api.MapGroup("/flows");
        flows.MapGet("/", async (int? page, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Set<FlowRecord>().AsNoTracking().OrderBy(x => x.Name).ThenByDescending(x => x.Version)
                .Skip(Math.Clamp(page ?? 0, 0, 10000) * 50).Take(50)
                .Select(x => new { x.Id, x.Name, x.Version, x.Enabled, x.DefinitionHash, x.CreatedUtc }).ToListAsync(ct);
        });
        flows.MapGet("/connections", (FlowConnectors connectors, IOptions<OperationOptions> operations) =>
            connectors.Describe().Concat(operations.Value.Connections.Select(x => (object)new { name = x.Key, kind = "database", ready = true })));
        flows.MapGet("/{name}/{version:int}", async (string name, int version, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var flow = await db.Set<FlowRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name && x.Version == version, ct);
            return flow is null ? Results.NotFound() : Results.Ok(new { flow.Id, flow.Name, flow.Version, flow.Enabled, flow.CreatedUtc,
                definition = JsonNode.Parse(flow.DefinitionJson) });
        });
        flows.MapPost("/validate", (JsonElement definition, FlowConnectors connectors, IOptions<OperationOptions> operations, HostOperationRegistry host) =>
        {
            try
            {
                var document = FlowParser.Parse(definition.GetRawText());
                return Results.Ok(new { valid = true, warnings = FlowPayloadValidator.MissingResources(document.Actions, connectors, operations.Value, host).ToArray() });
            }
            catch (FlowValidationException e) { return Results.BadRequest(new { valid = false, error = e.Message }); }
        });
        flows.MapPost("/", async (RegisterFlow input, FlowConnectors connectors, IOptions<OperationOptions> operations, HostOperationRegistry host,
            IDbContextFactory<RunnerDb> factory, HttpContext http, CancellationToken ct) =>
        {
            if (input.Name is null || !FlowParser.FlowName().IsMatch(input.Name) || input.Version is < 1 or > 1000000 || input.Definition.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "Name must use letters, digits, '.', '_' or '-'; version 1–1000000; definition must be an object" });
            var json = input.Definition.GetRawText();
            FlowDocument document;
            try { document = FlowParser.Parse(json); }
            catch (FlowValidationException e) { return Results.BadRequest(new { error = e.Message }); }
            if (FlowPayloadValidator.MissingResources(document.Actions, connectors, operations.Value, host).FirstOrDefault() is { } missing)
                return Results.BadRequest(new { error = missing });
            await using var db = await factory.CreateDbContextAsync(ct);
            // Child versions must already exist. Versions are immutable, so this also rules out a flow that contains itself.
            foreach (var child in document.All().Where(x => x.Type == "flow").Select(x => (Name: x.Settings["flow"]!.GetValue<string>(), Version: x.Settings["version"]!.GetValue<int>())).Distinct())
                if (!await db.Set<FlowRecord>().AnyAsync(x => x.Name == child.Name && x.Version == child.Version, ct)) return Results.BadRequest(new { error = $"Child flow {child.Name} v{child.Version} is not registered" });
            var record = new FlowRecord { Name = input.Name, Version = input.Version, DefinitionJson = json,
                DefinitionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))), CreatedUtc = DateTime.UtcNow };
            // Audit records the flow identity and hash, never the definition (it can contain SQL text).
            http.Items["RunnerAudit"] = $"flow {record.Name} v{record.Version} sha256:{record.DefinitionHash}";
            db.Add(record);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "Flow versions are immutable; register a new version" }); }
            return Results.Created($"/api/flows/{record.Name}/{record.Version}", new { record.Id, record.Name, record.Version, record.DefinitionHash });
        });
        flows.MapPost("/{name}/{version:int}/enabled", async (string name, int version, ToggleFlow input, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Set<FlowRecord>().Where(x => x.Name == name && x.Version == version)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, input.Enabled), ct) == 1 ? Results.NoContent() : Results.NotFound();
        });
    }
}
