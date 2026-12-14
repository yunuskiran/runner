using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
namespace Runner.Engine;

/// <summary>
/// An optional feature assembly (flows, data integration, ...) that contributes entities to <see cref="RunnerDb"/>
/// and versioned schema upgrades. Modules are trusted host code, registered at startup before the first context.
/// </summary>
public interface IRunnerModule
{
    string Name { get; }
    void ConfigureModel(ModelBuilder builder);
    IReadOnlyList<ModuleUpgrade> Upgrades { get; }
}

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
