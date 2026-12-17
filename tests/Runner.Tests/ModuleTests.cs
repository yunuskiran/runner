using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed class ModuleBoundaryTests
{
    [Fact] public void Core_engine_does_not_reference_modules_or_roslyn()
    {
        var references = typeof(RunnerDb).Assembly.GetReferencedAssemblies().Select(x => x.Name!).ToArray();
        Assert.DoesNotContain(references, x => x.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
        Assert.DoesNotContain(references, x => x is "Runner.Scripting" or "Runner.Operations" or "Runner.Flows" or "Runner.Integration" or "Runner.DbQueue");
    }

    [Fact] public void Module_versions_names_and_dashboards_are_consistent()
    {
        IRunnerModule[] modules = [new OperationsModule(), new ScriptingModule(), new Runner.Flows.FlowsModule(), new Runner.Integration.IntegrationModule(), new Runner.DbQueue.DbQueueModule()];
        Assert.Equal(modules.Length, modules.Select(x => x.Name).Distinct().Count());
        var versions = modules.SelectMany(x => x.Upgrades).Select(x => x.Version).ToArray();
        Assert.Equal(versions.Length, versions.Distinct().Count());
        Assert.All(versions, v => Assert.True(v > 7));
        foreach (var module in modules)
        {
            Assert.Matches("^[a-z]+$", module.Name);
            using var script = module.Dashboard!.Assembly.GetManifestResourceStream(module.Dashboard.ResourceName);
            Assert.NotNull(script); // Every module screen is embedded in its own assembly.
            Assert.All(module.AdminWritePrefixes, p => Assert.StartsWith("/api/", p));
        }
    }
}

public sealed partial class StoreTests
{
    [Fact] public async Task Scripting_module_creates_the_function_registry_on_a_core_only_database()
    {
        await using var db = factory.CreateDbContext();
        // A database initialized without the scripting module has the core v2 column but no Functions table.
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer() ? "DROP TABLE [dbo].[Functions]" : "DROP TABLE \"Functions\"");
        await SchemaUpgrade.ApplyAllAsync(db); await SchemaUpgrade.ApplyAllAsync(db);
        db.Set<FunctionDefinition>().Add(new FunctionDefinition { Name = "after", Version = 1, Source = "return 1;", SourceHash = ScriptCompiler.Hash("return 1;") });
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Set<FunctionDefinition>().CountAsync());
    }
}
