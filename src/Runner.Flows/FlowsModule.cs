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
    public const int SchemaVersion = 8, SignalsSchemaVersion = 12;
    public string Name => "flows";
    public string Title => "Flows";
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) => services.AddRunnerFlows(configuration);
    public void MapEndpoints(RouteGroupBuilder api) => api.MapFlows();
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
        new(SignalsSchemaVersion, "FlowSignals", typeof(FlowsModule).Assembly, "Runner.Flows.Migrations.012-flow-signals",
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
        if (request?.Flow is null || !FlowParser.FlowName().IsMatch(request.Flow) || request.Version < 1) return "Flow payload needs a flow name and a pinned version";
        if (request.Input.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)) return "Flow input must be a JSON object";
        if (request.Parent is { Depth: < 1 or > FlowRunner.MaxChildDepth }) return $"Child flows nest at most {FlowRunner.MaxChildDepth} levels";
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
            foreach (var nested in MissingResources(action.Children, connectors, operations, host)) yield return nested;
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
        services.AddSingleton<IJobPayloadValidator, FlowPayloadValidator>();
        services.AddSingleton<FlowLauncher>();
        services.AddSingleton<FlowRunStore>();
        services.AddSingleton<IJobCompletionParticipant, FlowRunParticipant>();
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

    /// <summary>Definition writes are Admin-only (they carry SQL text); running a flow is an ordinary Operator job submission.</summary>
    public static void MapFlows(this RouteGroupBuilder api)
    {
        // Operator: start a pinned flow version (writes under /api/flows need Admin, so runs live under /api/flow-runs).
        api.MapPost("/flow-runs/{name}/{version:int}", async (string name, int version, HttpContext http, IDbContextFactory<RunnerDb> factory,
            FlowLauncher launcher, ClusterClock clock, CancellationToken ct) =>
        {
            JsonNode? input;
            try { input = http.Request.ContentLength is 0 ? null : await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct); }
            catch (JsonException) { return Results.BadRequest(new { error = "Body must be a JSON object" }); }
            var key = http.Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 } header ? header : null;
            if (Admission.ReservedKey(key)) return Results.BadRequest(new { error = "Idempotency key uses a reserved prefix" });
            await using var db = await factory.CreateDbContextAsync(ct);
            var launch = await launcher.EnqueueAsync(db, name, version, input, key, null, clock.UtcNow, ct);
            http.Items["RunnerAudit"] = new { flow = name, version, job = launch.Job?.Id };
            return launch.Job is null ? Results.Json(new { error = launch.Error }, statusCode: launch.Status)
                : Results.Json(launch.Job, statusCode: launch.Status);
        }).RequireRateLimiting("submission");
        // Operator: resume a run that waits for an approval or another signal. The audit names the signal, never its payload.
        api.MapPost("/flow-runs/{jobId:guid}/signals/{name}", async (Guid jobId, string name, HttpContext http, FlowRunStore store, ClusterClock clock, CancellationToken ct) =>
        {
            if (!FlowParser.ActionName().IsMatch(name)) return Results.NotFound();
            http.Items["RunnerAudit"] = new { job = jobId, signal = name };
            if (http.Request.ContentLength > FlowRunStore.MaxSignalBytes) return Results.BadRequest(new { error = "Signal payload exceeds 16 KiB" });
            JsonNode? payload = null;
            var body = new byte[FlowRunStore.MaxSignalBytes + 1];
            var length = await http.Request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, ct);
            if (length > FlowRunStore.MaxSignalBytes) return Results.BadRequest(new { error = "Signal payload exceeds 16 KiB" });
            try { if (length > 0) payload = JsonNode.Parse(body.AsSpan(0, length)); }
            catch (JsonException) { return Results.BadRequest(new { error = "Body must be JSON" }); }
            var outcome = await store.SignalAsync(jobId, name, payload, http.User.Identity?.Name, clock.UtcNow, ct);
            return outcome.Error is null ? Results.Json(new { jobId, signal = name }, statusCode: outcome.Status) : Results.Json(new { error = outcome.Error }, statusCode: outcome.Status);
        });
        api.MapGet("/flow-runs/{jobId:guid}/waits", async (Guid jobId, FlowRunStore store, CancellationToken ct) =>
            await store.WaitsAsync(jobId, ct) is { } waits ? Results.Ok(waits.Select(x => new { x.Path, x.Signal, x.TimeoutUtc })) : Results.NotFound());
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
            var record = new FlowRecord { Name = input.Name, Version = input.Version, DefinitionJson = json,
                DefinitionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))), CreatedUtc = DateTime.UtcNow };
            // Audit records the flow identity and hash, never the definition (it can contain SQL text).
            http.Items["RunnerAudit"] = $"flow {record.Name} v{record.Version} sha256:{record.DefinitionHash}";
            await using var db = await factory.CreateDbContextAsync(ct);
            if (await FlowRunStore.MissingChildAsync(db, document, ct) is { } child) return Results.BadRequest(new { error = child });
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
