# Development

This cloud task already has an isolated checkout. Use this checkout; do not create a worktree unless the user explicitly requests one.

- Target .NET 11; honor global.json, Directory.Build.props and package lockfiles.
- Restore with `dotnet restore Runner.sln --locked-mode`; build Release, warnings are errors.
- Run `dotnet test tests/Runner.Tests -c Release`. For ownership/scheduling/storage changes, also run against PostgreSQL using TEST_POSTGRES and SQL Server using TEST_MSSQL (one per run) and run scripts/smoke.py.
- Keep credentials in environment variables or ignored local data paths. Do not commit operator keys, DSNs or DB files.
- Preserve at-least-once semantics, atomic schedule dispatch, lease-token and expiry checks. Never rely on in-memory locks for cross-instance correctness.
- Plugins are trusted code, not sandboxed code. No exactly-once promises for external side effects.
- Never add a NuGet package (or a package to any manifest) without the user's explicit approval in the conversation. `.claude/settings.json` denies `dotnet add … package` and reading or editing `.env` files.
- Use PostgreSQL or SQL Server for multi-instance deployments; local SQLite is a development/single-node option.
- Initial bootstrap uses EnsureCreated. The --upgrade-platform command applies core versions 2–7 (functions, operations, packages, cluster concurrency, operations platform and job checkpoints) 13 (schedule operations) and 14 (applications, schedule attempts), then module versions (8 and 12: flows, 9: integration, 10: scripting function registry, 11: dbqueue), and is repeatable. Module schema versions must be unique and above the core versions. Future model changes need new versioned upgrades, preservation/repeatability tests on both providers, and deployment planning.
- Roslyn scripting is disabled by default and runs trusted code with host privileges. Preserve immutable function versions, queued function IDs, result fencing and cooperative cancellation; never describe in-process scripting as sandboxed.

- Built-in database/process operations use named Operations resources. Keep connection strings, executable paths and webhook secrets out of payloads and resource API responses. Never add shell-based execution.
- Applications come from configuration or from the Admin-only setup (/api/applications, reads included, through IRunnerModule.AdminPrefixes). Program paths appear only there; setting values of an inspected file never leave the server. Keep shells and batch files refused and ApplicationFolders enforced when definitions are read, not only when saved.
- Runner.AppHook is loaded into other people's applications: keep it on net6.0 without package references, never let it throw into the application, and keep the environment variables it uses away from programs the application starts. Job settings must match the application's AllowedSettings; SettingsFile edits only a temporary copy, never the installed folder. Application spans pass the ChildSpans allow list.
- Completion, journal and terminal alert writes must commit atomically with valid lease ownership. Webhook deliveries are at least once; preserve delivery fencing and receiver deduplication IDs.
- Set TEST_DATABASE_POSTGRES and TEST_DATABASE_MSSQL to exercise real provider operations; default runs explicitly skip those two checks when services are unconfigured. Run SMOKE_OPERATIONS=true for logs, reports, process and signed webhook delivery checks.

- Dashboard-installed packages implement IRunnerPlugin and run via runner.plugin. Preserve immutable package blobs/digests, entry-point validation, activation revision/history and enqueue-time version pinning. Disabled package channels must be filtered in both job claims and schedule dispatch.
- User-selected files/folders are uploaded; never require a fixed source plugin folder or add Windows Service/SCM integration. Never execute a job-supplied DLL path.
- For packaging changes run scripts/package_smoke.py with all three job storage providers. Package upload size limits, portable paths, dependency loading, pause/resume and rollback are part of the contract.

- SQL Server storage uses dbo and per-column Latin1_General_100_BIN2 collation for consistent case-sensitive keys. Nullable idempotency keys must allow multiple NULLs through the SQL Server filtered unique index. Preserve provider-specific versioned SQL and repeatable schema-ledger inserts.

- Sequential plugin mode uses a shared channel lease across versions. Always lock the channel row before job row writes in claims, renewal, completion, expiry and mode changes; preserve the token/expiry checks and transaction boundaries. Process-local locks cannot enforce cluster policy.
- Changing execution mode requires all valid leases for that package to drain. The plugin attribute sets only a newly installed package ID's initial policy; channel policy is operator-managed afterward.
- SDK package artifacts stay in artifacts/nuget. Do not publish to an external feed without an explicit release instruction/endpoint. Keep the Runner.Contracts assembly identity compatible and ensure the SDK target excludes it from plugin runtime output.
- Verify SDK consumers from the packed local feed and run scripts/cluster_smoke.py on PostgreSQL and MSSQL for concurrency changes. It starts two processes and kills one to verify recovery.

- Platform changes require scripts/platform_smoke.py on PostgreSQL/MSSQL. Keep node drain in the SQL claim predicate, manifest placement before candidate limits, admission locking before enqueue writes, and bounded scheduler/retention work.
- Lease execution uses the sampled DB/monotonic ClusterClock; do not add per-job DB clock reads. Node heartbeat and idle dispatch timing must not scale with the configured slot count.
- Process-mode package/function children must start before web/DB/auth initialization, scrub parent secrets, bound IPC, terminate on parent EOF and cancellation, and preserve parent-side lease fencing for logs/results. Process isolation is not an untrusted-code sandbox.
- Enforce roles server-side, persist audit intent before authenticated mutations, omit payload/source/SQL/secrets, and keep session-version revocation plus OIDC code/PKCE validation. Run scripts/oidc_smoke.cjs for authentication changes.
- Workflow dependencies must survive retention and manual retry; calendar changes need DST/misfire coverage. scripts/load_smoke.py measures idle command rate separately from job throughput; never claim local measurements certify production capacity.

- Comparative benchmarks live outside Runner.sln in tools/Runner.Benchmarks; keep Hangfire/Quartz out of production dependencies. Use real persistent SQL stores, equal in-process bodies/node counts, server-side filtered metrics, separate result/observer traffic and explicit configuration profiles. Smoke checks are functional checks, not performance evidence; do not assert a universal winner from local measurements.

- Dispatch windows share candidate reads only: recheck SQL eligibility and snapshot attempt/state/token for every lease, commit each journal before yielding, cap body reads by free slots, and stop mid-window after local heartbeat failure. Preserve the background-probe next-cycle fallback; polling settings must stay explicit in before/after benchmarks.

- Flows (Runner.Flows) are an optional module: definitions are immutable versions, SQL text stays static with values passed as parameters, HTTP stays under a named connection's base address without redirects, and only checkpointed steps (http/database/mail/wait/flow) are replayed; variables and control steps are recomputed, so they must stay deterministic. Waiting steps suspend through JobSuspendedException without using an attempt; a scope never catches a suspend, cancellation or lease loss, and a recorded failure is replayed frozen. Signed webhooks live outside /api and authenticate themselves. Run scripts/flow_browser.py for designer changes. Checkpoint writes are lease-fenced; external side effects remain at least once.
- Integrations (Runner.Integration) keep one run per name through a DB run lease, commit the watermark only after all batches with token fencing and never backwards, validate and quote identifiers, and always parameterize values. Loads are at least once; only upsert targets converge on retry.
- Keep Runner.Engine free of module and Roslyn references. Modules implement IRunnerModule (model, versioned upgrades, services, endpoints, Admin write prefixes, embedded dashboard script), are listed in HostModules and enabled with Modules:<name>:Enabled. Payload validation for module job types goes through IJobPayloadValidator for jobs, schedules and workflows alike.
