# Core and modules

Runner is a small core plus optional modules.

**The core (`Runner.Engine`, `Runner.Contracts`, `Runner.Host`)** owns:

- Durable jobs, leases, retries and the journal
- Schedules, workflows and admission control
- Worker nodes, alerts and audit
- Named Operations resources (database connections, applications)
- The plugin package system (`runner.plugin`)
- Security and the dashboard shell

**Modules** are separate assemblies linked by the host. Each one contributes its own:

- entities and versioned schema upgrade
- services, job handlers and payload validation
- API endpoints and Admin-only write paths
- dashboard screen

| Module | Assembly | Job type | Schema | Enabled by default |
|---|---|---|---|---|
| `operations`: ready-to-run DB commands and applications | `Runner.Operations` | `runner.database`, `runner.process` | — (applications set up in the dashboard: core version 14) | yes |
| `scripting`: C# function registry (Roslyn) | `Runner.Scripting` | `runner.script` | v10 (`Functions`) | yes; C# runs only when `Scripting:Enabled=true` |
| `flows`: Logic Apps-style automation | `Runner.Flows` | `runner.flow` | v8 | yes |
| `integration`: ODI-style data loads | `Runner.Integration` | `runner.integration` | v9 | yes |

## Turning a module off

Set `Modules:<name>:Enabled=false`, for example with the environment variable `Modules__flows__Enabled=false`. A disabled module then has:

- no handler, so jobs of its type are rejected at submission
- no endpoints
- no dashboard link or screen
- no tables in a newly initialized database

Existing data is left untouched.

Enable the same modules on every node in a cluster. Claims do not filter by job type, so a node without a module's handler would still claim that module's jobs and fail them as an unknown handler, sending them through retry and dead-letter.

Integration reuses the HTTP connection settings from `Flows:Http` and works with the flows module turned off.

## Writing a module

A module implements `IRunnerModule` from `Runner.Engine`:

```csharp
public sealed class MyModule : IRunnerModule
{
    public string Name => "mymodule";                  // configuration key and /modules/mymodule.js
    public string Title => "My module";
    public void ConfigureModel(ModelBuilder builder) { /* entities, tables */ }
    public IReadOnlyList<ModuleUpgrade> Upgrades => []; // unique versions above the core's
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { /* IJobHandler, IJobPayloadValidator */ }
    public void MapEndpoints(RouteGroupBuilder api) { /* under the authenticated /api group */ }
    public IReadOnlyList<string> AdminWritePrefixes => ["/api/mymodule"];
    public ModuleDashboard? Dashboard => new(typeof(MyModule).Assembly, "MyModule.mymodule.js");
}
```

Then add it to `HostModules.Available` in `Runner.Host`.

The dashboard script is an embedded resource. It calls `mountModule(id, title, html, onRefresh)` and can use the dashboard helpers (`api`, `act`, `esc`, `status`, `sessionRoles`). The page's Content-Security-Policy (`script-src 'self'`) applies, so the script must not use inline handlers.

## Rules a module must follow

- **Server-side enforcement.** Roles are enforced on the server through `AdminWritePrefixes` and the core role rules. Audit stores only identities and hashes, never definitions, SQL or secrets.
- **Versioned upgrades.** Each upgrade has a probe table, provider scripts for PostgreSQL, SQL Server and SQLite, and a verification step. It must be repeatable, and its version must be unique and above 7.
- **Trusted code.** Modules run with host privileges. They are not a sandbox.
- **Child processes.** Process-mode children start before configuration is loaded. A module that runs source code in a child, as scripting does, registers a `ChildExecution.SourceRunner` in `HostModules.RegisterChildRunners`.
