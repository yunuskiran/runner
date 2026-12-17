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
using Runner.Flows;
namespace Runner.Integration;

/// <summary>ODI-style scheduled data integration as an optional module (schema version 9).</summary>
public sealed class IntegrationModule : IRunnerModule
{
    public const int SchemaVersion = 9;
    public string Name => "integration";
    public string Title => "Integrations";
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) => services.AddRunnerIntegration(configuration);
    public void MapEndpoints(RouteGroupBuilder api) => api.MapIntegrations();
    public IReadOnlyList<string> AdminWritePrefixes => ["/api/integrations"];
    public ModuleDashboard Dashboard => new(typeof(IntegrationModule).Assembly, "Runner.Integration.integration.js");
    public void ConfigureModel(ModelBuilder builder)
    {
        var record = builder.Entity<IntegrationRecord>();
        record.ToTable("Integrations");
        record.HasIndex(x => new { x.Name, x.Version }).IsUnique();
        record.Property(x => x.Name).HasMaxLength(120);
        record.Property(x => x.DefinitionHash).HasMaxLength(64);
        var state = builder.Entity<IntegrationState>();
        state.ToTable("IntegrationStates");
        state.HasKey(x => x.Name);
        state.Property(x => x.Name).HasMaxLength(120);
        state.Property(x => x.Watermark).HasMaxLength(200);
    }
    public IReadOnlyList<ModuleUpgrade> Upgrades { get; } =
    [
        new(SchemaVersion, "Integrations", typeof(IntegrationModule).Assembly, "Runner.Integration.Migrations.009-integration", async (db, ct) =>
        {
            await db.Set<IntegrationRecord>().AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct);
            await db.Set<IntegrationState>().AsNoTracking().OrderBy(x => x.Name).Take(1).ToListAsync(ct);
        })
    ];
}

public sealed class IntegrationPayloadValidator(FlowConnectors connectors, IOptions<OperationOptions> operations) : IJobPayloadValidator
{
    public bool Handles(string type) => type == IntegrationJobHandler.JobType;
    public async Task<string?> ValidateAsync(string type, JsonElement payload, RunnerDb db, CancellationToken ct)
    {
        IntegrationRunRequest? request;
        try { request = payload.Deserialize<IntegrationRunRequest>(JsonSerializerOptions.Web); }
        catch (JsonException) { return "Integration payload must be {\"integration\":name,\"version\":n}"; }
        if (request?.Integration is null || !IntegrationParser.IntegrationName().IsMatch(request.Integration) || request.Version < 1) return "Integration payload needs a name and a pinned version";
        var record = await db.Set<IntegrationRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == request.Integration && x.Version == request.Version, ct);
        if (record is null || !record.Enabled) return "Unknown or disabled integration version";
        return MissingResources(IntegrationParser.Parse(record.DefinitionJson), connectors, operations.Value);
    }

    public static string? MissingResources(IntegrationDocument d, FlowConnectors connectors, OperationOptions operations)
    {
        bool Has(string type, string name) => type == "database" ? operations.Connections.TryGetValue(name, out var c) && c.Provider is "Postgres" or "Mssql" : connectors.HasHttp(name);
        if (!Has(d.Source.Type, d.Source.Connection)) return $"Source {d.Source.Type} connection '{d.Source.Connection}' is not configured";
        if (!Has(d.Target.Type, d.Target.Connection)) return $"Target {d.Target.Type} connection '{d.Target.Connection}' is not configured";
        return null;
    }
}

public sealed record RegisterIntegration(string Name, int Version, JsonElement Definition);
public sealed record ToggleIntegration(bool Enabled);
public sealed record ResetWatermark(string? Watermark);

public static class IntegrationRegistration
{
    public static IServiceCollection AddRunnerIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddFlowConnectors(configuration);
        services.AddSingleton<IntegrationRunner>();
        services.AddScoped<IntegrationJobHandler>();
        services.AddScoped<IJobHandler>(s => s.GetRequiredService<IntegrationJobHandler>());
        services.AddSingleton<IJobPayloadValidator, IntegrationPayloadValidator>();
        return services;
    }

    /// <summary>Definition and watermark writes are Admin-only; runs and schedules use the normal job/schedule APIs.</summary>
    public static void MapIntegrations(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/integrations");
        group.MapGet("/", async (int? page, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var records = await db.Set<IntegrationRecord>().AsNoTracking().OrderBy(x => x.Name).ThenByDescending(x => x.Version)
                .Skip(Math.Clamp(page ?? 0, 0, 10000) * 50).Take(50)
                .Select(x => new { x.Id, x.Name, x.Version, x.Enabled, x.DefinitionHash, x.CreatedUtc }).ToListAsync(ct);
            var names = records.Select(x => x.Name).Distinct().ToArray();
            var states = await db.Set<IntegrationState>().AsNoTracking().Where(x => names.Contains(x.Name)).ToDictionaryAsync(x => x.Name, ct);
            return records.Select(x => new
            {
                x.Id, x.Name, x.Version, x.Enabled, x.DefinitionHash, x.CreatedUtc,
                state = states.TryGetValue(x.Name, out var s) ? new { s.Watermark, s.WatermarkUpdatedUtc, running = s.RunToken != null, s.LastJobId, s.LastRowsRead, s.LastRowsWritten, s.LastFinishedUtc } : null
            });
        });
        group.MapGet("/{name}/{version:int}", async (string name, int version, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var record = await db.Set<IntegrationRecord>().AsNoTracking().SingleOrDefaultAsync(x => x.Name == name && x.Version == version, ct);
            return record is null ? Results.NotFound() : Results.Ok(new { record.Id, record.Name, record.Version, record.Enabled, record.CreatedUtc, definition = JsonNode.Parse(record.DefinitionJson) });
        });
        group.MapPost("/validate", (JsonElement definition, FlowConnectors connectors, IOptions<OperationOptions> operations) =>
        {
            try
            {
                var document = IntegrationParser.Parse(definition.GetRawText());
                return Results.Ok(new { valid = true, warning = IntegrationPayloadValidator.MissingResources(document, connectors, operations.Value),
                    previewSql = document.Target.Type == "database" ? IntegrationSql.Build(document, operations.Value.Connections.GetValueOrDefault(document.Target.Connection)?.Provider == "Mssql", 1) : null });
            }
            catch (IntegrationValidationException e) { return Results.BadRequest(new { valid = false, error = e.Message }); }
        });
        group.MapPost("/", async (RegisterIntegration input, FlowConnectors connectors, IOptions<OperationOptions> operations, IDbContextFactory<RunnerDb> factory, HttpContext http, CancellationToken ct) =>
        {
            if (input.Name is null || !IntegrationParser.IntegrationName().IsMatch(input.Name) || input.Version is < 1 or > 1000000 || input.Definition.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "Name must use letters, digits, '.', '_' or '-'; version 1–1000000; definition must be an object" });
            var json = input.Definition.GetRawText();
            try
            {
                if (IntegrationPayloadValidator.MissingResources(IntegrationParser.Parse(json), connectors, operations.Value) is { } missing) return Results.BadRequest(new { error = missing });
            }
            catch (IntegrationValidationException e) { return Results.BadRequest(new { error = e.Message }); }
            var record = new IntegrationRecord { Name = input.Name, Version = input.Version, DefinitionJson = json,
                DefinitionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))), CreatedUtc = DateTime.UtcNow };
            http.Items["RunnerAudit"] = $"integration {record.Name} v{record.Version} sha256:{record.DefinitionHash}";
            await using var db = await factory.CreateDbContextAsync(ct);
            db.Add(record);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "Integration versions are immutable; register a new version" }); }
            return Results.Created($"/api/integrations/{record.Name}/{record.Version}", new { record.Id, record.Name, record.Version, record.DefinitionHash });
        });
        group.MapPost("/{name}/{version:int}/enabled", async (string name, int version, ToggleIntegration input, IDbContextFactory<RunnerDb> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Set<IntegrationRecord>().Where(x => x.Name == name && x.Version == version)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, input.Enabled), ct) == 1 ? Results.NoContent() : Results.NotFound();
        });
        // Operators sometimes need a full reload: resetting is only allowed while no run holds the lease.
        group.MapPost("/{name}/watermark", async (string name, ResetWatermark input, IDbContextFactory<RunnerDb> factory, HttpContext http, CancellationToken ct) =>
        {
            if (input.Watermark?.Length > 200) return Results.BadRequest(new { error = "Watermark too long" });
            http.Items["RunnerAudit"] = $"integration {name} watermark reset";
            await using var db = await factory.CreateDbContextAsync(ct);
            var now = DateTime.UtcNow;
            return await db.Set<IntegrationState>().Where(x => x.Name == name && (x.RunToken == null || x.RunLeaseUtc <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Watermark, input.Watermark).SetProperty(x => x.WatermarkUpdatedUtc, DateTime.UtcNow), ct) == 1
                ? Results.NoContent() : Results.Conflict(new { error = "Unknown integration state or a run is in progress" });
        });
    }
}
