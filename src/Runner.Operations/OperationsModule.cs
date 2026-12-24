using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Operations;

/// <summary>
/// Ready-to-run jobs over the core's named Operations resources: <c>runner.database</c> runs a parameterized command on a
/// configured connection and <c>runner.process</c> starts an application without a shell. Applications come from
/// configuration or from the Admin-only setup screen; payloads name resources only.
/// </summary>
public sealed class OperationsModule : IRunnerModule
{
    public string Name => "operations";
    public string Title => "Ready to run";
    public void ConfigureModel(ModelBuilder builder) { }
    public IReadOnlyList<ModuleUpgrade> Upgrades => [];
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<DatabaseJobHandler>(); services.AddScoped<ProcessJobHandler>();
        services.AddScoped<IJobHandler>(s => s.GetRequiredService<DatabaseJobHandler>());
        services.AddScoped<IJobHandler>(s => s.GetRequiredService<ProcessJobHandler>());
        services.AddSingleton<IJobPayloadValidator, OperationPayloadValidator>();
    }
    public void MapEndpoints(RouteGroupBuilder api) { api.MapApplications(); api.MapPreviousVersions(); }
    /// <summary>Setup shows folders and program paths of the server, so reading it needs Admin too.</summary>
    public IReadOnlyList<string> AdminPrefixes => ["/api/applications"];
    public ModuleDashboard Dashboard => new(typeof(OperationsModule).Assembly, "Runner.Operations.operations.js");
}

public sealed class OperationPayloadValidator(DatabaseCommands database, ApplicationCommands applications) : IJobPayloadValidator
{
    public bool Handles(string type) => type is DatabaseJobHandler.JobType or ProcessJobHandler.JobType;
    public async Task<string?> ValidateAsync(string type, JsonElement payload, RunnerDb db, CancellationToken ct) =>
        await ValidAsync(type, payload, ct) ? null : "Invalid operation: unknown resource, arguments or limits";
    private async Task<bool> ValidAsync(string type, JsonElement payload, CancellationToken ct)
    {
        try
        {
            return type == DatabaseJobHandler.JobType
                ? await database.IsValidAsync(payload.Deserialize<DatabaseRequest>(JsonSerializerOptions.Web), ct)
                : await applications.IsValidAsync(payload.Deserialize<ProcessRequest>(JsonSerializerOptions.Web), ct);
        }
        catch (JsonException) { return false; }
    }
}

public sealed class DatabaseJobHandler(DatabaseCommands commands) : IJobHandler
{
    public const string JobType = "runner.database";
    public string Type => JobType;
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<DatabaseRequest>(context.Payload, JsonSerializerOptions.Web)
            ?? throw new JobExecutionException("invalid_database_operation");
        context.ReportResult?.Invoke(JsonSerializer.Serialize(await commands.RunAsync(request, ct)));
    }
}
public sealed class ProcessJobHandler(ApplicationCommands commands, ApplicationTrials trials, ApplicationCatalog catalog, ClusterClock clock) : IJobHandler
{
    public const string JobType = "runner.process";
    public string Type => JobType;
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<ProcessRequest>(context.Payload, JsonSerializerOptions.Web)
            ?? throw new JobExecutionException("invalid_application_operation");
        if (request.TrialOf is not null) { context.ReportResult?.Invoke(JsonSerializer.Serialize(await trials.RunAsync(request, context, ct))); return; }
        var result = await commands.ExecuteAsync(request, context, ct);
        context.ReportResult?.Invoke(JsonSerializer.Serialize(result));
        // The work is done: a problem with the comparison must not repeat it. A run of the previous version is nothing to compare with.
        if (request.Version is null && await catalog.FindAsync(request.Application, ct) is { Trial: not null })
            try { await trials.PlanAsync(context.JobId, request, clock.UtcNow, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { if (context.WriteLogAsync is { } write) await write("Warning", "The new version could not be tried: " + e.GetType().Name, ct); }
    }
}
