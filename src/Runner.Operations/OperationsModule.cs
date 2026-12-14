using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Operations;

/// <summary>
/// Ready-to-run jobs over the core's named Operations resources: <c>runner.database</c> runs a parameterized command on a
/// configured connection and <c>runner.process</c> starts a configured application without a shell. Connection strings
/// and executable paths stay in configuration; payloads name resources only.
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
    public ModuleDashboard Dashboard => new(typeof(OperationsModule).Assembly, "Runner.Operations.operations.js");
}

public sealed class OperationPayloadValidator(DatabaseCommands database, ApplicationCommands applications) : IJobPayloadValidator
{
    public bool Handles(string type) => type is DatabaseJobHandler.JobType or ProcessJobHandler.JobType;
    public Task<string?> ValidateAsync(string type, JsonElement payload, RunnerDb db, CancellationToken ct) =>
        Task.FromResult(Valid(type, payload) ? null : "Invalid operation: unknown resource, arguments or limits");
    private bool Valid(string type, JsonElement payload)
    {
        try
        {
            return type == DatabaseJobHandler.JobType
                ? database.IsValid(payload.Deserialize<DatabaseRequest>(JsonSerializerOptions.Web))
                : applications.IsValid(payload.Deserialize<ProcessRequest>(JsonSerializerOptions.Web));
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
public sealed class ProcessJobHandler(ApplicationCommands commands) : IJobHandler
{
    public const string JobType = "runner.process";
    public string Type => JobType;
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<ProcessRequest>(context.Payload, JsonSerializerOptions.Web)
            ?? throw new JobExecutionException("invalid_application_operation");
        var result = await commands.ExecuteAsync(request, context, ct);
        context.ReportResult?.Invoke(JsonSerializer.Serialize(result));
    }
}
