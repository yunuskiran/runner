using Runner.Engine;
using Runner.Flows;
using Runner.Integration;
using Runner.Operations;
using Runner.Scripting;
namespace Runner.Host;

/// <summary>
/// Composition root for optional modules. The engine and core host never reference a module; this list links the
/// module assemblies shipped with the host, and <c>Modules:&lt;Name&gt;:Enabled</c> (default true) turns each one on.
/// Scripting additionally requires <c>Scripting:Enabled</c> before any C# runs.
/// </summary>
public static class HostModules
{
    public static IRunnerModule[] Available => [new OperationsModule(), new ScriptingModule(), new FlowsModule(), new IntegrationModule(), new Runner.DbQueue.DbQueueModule()];

    /// <summary>Process-mode children start before configuration and the web host; they only need module runners.</summary>
    public static void RegisterChildRunners() => ScriptingModule.RegisterChildRunner();

    public static void Register(WebApplicationBuilder builder)
    {
        foreach (var module in Available.Where(m => builder.Configuration.GetValue($"Modules:{m.Name}:Enabled", true)))
            RunnerModules.Register(module);
        foreach (var module in RunnerModules.All) module.ConfigureServices(builder.Services, builder.Configuration);
    }

    public static void Map(WebApplication app, RouteGroupBuilder api)
    {
        foreach (var module in RunnerModules.All) { module.MapEndpoints(api); module.MapPublicEndpoints(app); }
        api.MapGet("/modules", () => RunnerModules.All.Where(m => m.Dashboard is not null)
            .Select(m => new { name = m.Name, title = m.Title, script = $"/modules/{m.Name}.js" }));
        app.MapGet("/modules/{name}.js", (string name) =>
        {
            var dashboard = RunnerModules.All.FirstOrDefault(m => m.Name == name)?.Dashboard;
            var stream = dashboard?.Assembly.GetManifestResourceStream(dashboard.ResourceName);
            return stream is null ? Results.NotFound() : Results.Stream(stream, "text/javascript");
        }).RequireAuthorization();
    }

    /// <summary>Runs every module validator that handles the job type; returns the first operator-facing error.</summary>
    public static async Task<string?> PayloadErrorAsync(IServiceProvider services, string type, System.Text.Json.JsonElement payload, RunnerDb db, CancellationToken ct, bool schedule = false)
    {
        if (payload.GetRawText() is var raw && RunFiles.Any(raw))
        {
            if (!schedule) return "The name of an arrived file is only known to a schedule that a file starts";
            if (RunFiles.Problem(raw) is { } wrong) return wrong;
            using var sample = System.Text.Json.JsonDocument.Parse(RunFiles.Resolve(raw, Path.Combine(Path.GetTempPath(), "file.txt")));
            payload = sample.RootElement.Clone();
        }
        // Validators see what a job would receive: a changing date must be valid where it is used.
        if (payload.GetRawText() is var text && RunDates.Any(text))
        {
            if (RunDates.Problem(text) is { } problem) return problem;
            using var today = System.Text.Json.JsonDocument.Parse(RunDates.Resolve(text, DateOnly.FromDateTime(DateTime.UtcNow)));
            payload = today.RootElement.Clone();
        }
        foreach (var validator in services.GetServices<IJobPayloadValidator>().Where(v => v.Handles(type)))
            if (await validator.ValidateAsync(type, payload, db, ct) is { } error) return error;
        return null;
    }
}
