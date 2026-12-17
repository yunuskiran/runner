using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Runner.Contracts;
using Runner.Engine;
namespace Runner.Scripting;

/// <summary>
/// Database-registered C# functions executed by Roslyn (schema version 10 owns the Functions table). Scripting stays
/// disabled unless <c>Scripting:Enabled</c> is true; scripts run trusted code with host privileges and are not sandboxed.
/// </summary>
public sealed class ScriptingModule : IRunnerModule
{
    public const int SchemaVersion = 10;
    public string Name => "scripting";
    public string Title => "Functions";

    public void ConfigureModel(ModelBuilder builder)
    {
        var function = builder.Entity<FunctionDefinition>();
        function.ToTable("Functions");
        function.HasIndex(x => new { x.Name, x.Version }).IsUnique();
        function.Property(x => x.Name).HasMaxLength(120);
        function.Property(x => x.SourceHash).HasMaxLength(64);
    }

    public IReadOnlyList<ModuleUpgrade> Upgrades { get; } =
    [
        new(SchemaVersion, "Functions", typeof(ScriptingModule).Assembly, "Runner.Scripting.Migrations.010-functions",
            async (db, ct) => await db.Set<FunctionDefinition>().AsNoTracking().OrderBy(x => x.Id).Take(1).ToListAsync(ct))
    ];

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ScriptingOptions>(configuration.GetSection("Scripting"));
        services.AddSingleton<ScriptCompiler>();
        services.AddSingleton<IJobPayloadValidator, FunctionPayloadValidator>();
        if (!configuration.GetValue<bool>("Scripting:Enabled")) return;
        services.AddScoped<ScriptFunctionHandler>();
        services.AddScoped<IJobHandler>(s => s.GetRequiredService<ScriptFunctionHandler>());
    }

    public void MapEndpoints(RouteGroupBuilder api) => api.MapFunctions();
    public IReadOnlyList<string> AdminWritePrefixes => ["/api/functions"];
    public ModuleDashboard Dashboard => new(typeof(ScriptingModule).Assembly, "Runner.Scripting.scripting.js");

    /// <summary>Lets an isolated child process compile and run function source. Call before <see cref="ChildExecution.RunAsync"/>.</summary>
    public static void RegisterChildRunner() => ChildExecution.SourceRunner = async (request, services, context, ct) =>
    {
        using var compiler = new ScriptCompiler();
        using var payload = JsonDocument.Parse(request.Payload);
        var runner = compiler.Compile(request.Source!, ct);
        return await runner(new ScriptGlobals(request.JobId, request.Attempt, payload.RootElement.GetProperty("arguments"), ct)
        {
            Db = services.GetRequiredService<DatabaseCommands>(),
            Apps = new FunctionApplications(services.GetRequiredService<ApplicationCommands>(), context),
            Log = new FunctionLog(context)
        }, ct);
    };
}
