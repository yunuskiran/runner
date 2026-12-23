using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
namespace Runner.Engine;

/// <summary>
/// An optional feature assembly (scripting, ready-to-run operations, flows, data integration, ...) built on the core
/// engine. A module contributes entities and versioned upgrades, services and job handlers, API endpoints, payload
/// validation and a dashboard screen. Modules are trusted host code, linked by the host and enabled by configuration
/// (<c>Modules:&lt;Name&gt;:Enabled</c>); they are not a sandbox.
/// </summary>
public interface IRunnerModule
{
    /// <summary>Stable lower-case identifier, also used in configuration and the dashboard script URL.</summary>
    string Name { get; }
    /// <summary>Operator-facing name for the dashboard navigation.</summary>
    string Title => Name;
    void ConfigureModel(ModelBuilder builder);
    IReadOnlyList<ModuleUpgrade> Upgrades { get; }
    /// <summary>Registers services, job handlers (<c>IJobHandler</c>) and payload validators.</summary>
    void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    /// <summary>Maps endpoints under the authenticated <c>/api</c> group.</summary>
    void MapEndpoints(RouteGroupBuilder api) { }
    /// <summary>
    /// Maps endpoints outside <c>/api</c>, without a session or role. Each one must authenticate its caller itself
    /// (for example with a request signature), bound its input and persist its own audit intent.
    /// </summary>
    void MapPublicEndpoints(IEndpointRouteBuilder app) { }
    /// <summary>API path prefixes (for example <c>/api/flows</c>) whose writes require the Admin role.</summary>
    IReadOnlyList<string> AdminWritePrefixes => [];
    /// <summary>API path prefixes that need the Admin role for reading as well.</summary>
    IReadOnlyList<string> AdminPrefixes => [];
    /// <summary>Embedded dashboard script that renders the module's screen, or null for a module without UI.</summary>
    ModuleDashboard? Dashboard => null;
}

/// <summary>A dashboard script embedded in the module assembly, served as <c>/modules/{name}.js</c> to signed-in users.</summary>
public sealed record ModuleDashboard(Assembly Assembly, string ResourceName);

/// <summary>
/// A repeatable module upgrade recorded in the shared <c>__RunnerSchema</c> ledger. The script is applied only when
/// <paramref name="ProbeTable"/> is absent; <paramref name="VerifyAsync"/> must read the full new shape.
/// Resources are named <c>{ResourcePrefix}.{postgres|mssql|sqlite}.sql</c>; SQL Server batches split on <c>GO</c>.
/// </summary>
public sealed record ModuleUpgrade(int Version, string ProbeTable, Assembly ResourceAssembly, string ResourcePrefix,
    Func<RunnerDb, CancellationToken, Task> VerifyAsync);

/// <summary>Validates a job/schedule payload for a module-owned job type at submission time.</summary>
public interface IJobPayloadValidator
{
    bool Handles(string type);
    /// <summary>Returns an operator-facing error, or null when the payload is valid.</summary>
    Task<string?> ValidateAsync(string type, JsonElement payload, RunnerDb db, CancellationToken ct);
}

public static class RunnerModules
{
    private static readonly object Gate = new();
    private static ImmutableArray<IRunnerModule> modules = [];

    /// <summary>Idempotent by module name. Call during startup; the EF model is keyed by the registered set.</summary>
    public static void Register(IRunnerModule module)
    {
        lock (Gate)
            if (!modules.Any(x => x.Name == module.Name)) modules = modules.Add(module);
    }

    public static ImmutableArray<IRunnerModule> All => modules;
    internal static string ModelKey => string.Join(",", modules.Select(x => x.Name).Order(StringComparer.Ordinal));
}

/// <summary>Caches one EF model per registered module set, so a module registered later never sees a stale model.</summary>
internal sealed class RunnerModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) => (context.GetType(), RunnerModules.ModelKey, designTime);
}
