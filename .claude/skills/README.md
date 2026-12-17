# Project skills

These skills were imported from [affaan-m/ecc](https://github.com/affaan-m/ecc)
(commit `4adeee6732a12d1540f49a4d50a38ce8c97f9a53`, MIT licensed, see `ECC-LICENSE`).
Only skills relevant to a .NET 10 job runner were taken; Node/Next.js, marketing and
domain-specific skills were left out. `security-review` was renamed to
`ecc-security-review` so it does not shadow the built-in Claude Code command.

`AGENTS.md` always wins over a skill. The skills are general guidance; Runner's
invariants (lease fencing, atomic dispatch, provider-specific SQL, no shell execution,
versioned schema upgrades) are stricter and take precedence.

| Skill | Use it in Runner for |
|---|---|
| `dotnet-patterns` | Any C# change in `src/` (async/cancellation, options, DI, minimal APIs) |
| `csharp-testing` | xUnit tests in `tests/Runner.Tests` |
| `tdd-workflow` | New features: failing test first, then implementation |
| `verification-loop` | Before committing: restore `--locked-mode`, Release build, tests, diff review |
| `database-migrations` | New `--upgrade-platform` schema versions (both providers, repeatable) |
| `postgres-patterns` | Claim/dispatch SQL, indexes, `FOR UPDATE SKIP LOCKED` |
| `latency-critical-systems` | Claim latency, polling cadence, p50/p95 measurement |
| `data-throughput-accelerator` | Data-integration (ETL) batch sizing and bulk writes |
| `api-design` / `contract-first` | Dashboard/REST endpoints under `src/Runner.Host` |
| `api-connector-builder` | New Operations connectors (HTTP, SMTP, database) |
| `coding-standards` | General review |
| `ecc-security-review` | Auth, secrets, webhook and operation-resource changes |
| `docker-patterns` / `deployment-patterns` | `Dockerfile`, `compose.yaml`, CI |
| `git-workflow` | Branching and commit hygiene |
