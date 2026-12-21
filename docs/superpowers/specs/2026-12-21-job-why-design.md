# "Why isn't this job running?" — design

## Intent

An operator who opens a waiting job sees, in one sentence, why it has not started and when it can start, without
querying the database. Every fact needed already lives in the Runner database; today the job details dialog shows raw
JSON (job, attempts, logs) and leaves the diagnosis to the operator.

## Goals

- `GET /api/jobs/{id}/why` returns `{ state, code, message, detail, blockers[] }` in English. Viewer role is enough.
- The job details dialog shows the message as a banner above the existing JSON.
- The reasons match the real claim decision (`JobStore.Eligible` plus the claim-time channel checks) on SQLite,
  PostgreSQL and SQL Server.

## Non-goals

- Schedules ("why didn't my schedule fire?") and DbQueue messages ("session busy", "not visible yet"): later steps.
- Predicting an exact start time. "Ahead in line" is a count, not an ETA.
- Changing claim behaviour.

## Anti-goals

- An explanation that disagrees with what the claim query does. That is worse than none.
- Payloads, results, connection strings or other secrets in the response.
- Per-job work on the claim path: the explainer runs only when someone asks.

## Behaviour

Checks run in a fixed order. The first failing one is `code`/`message`; every failing one is listed in `blockers`.

| Code | Condition | Message (example) |
|---|---|---|
| `finished` | Succeeded, DeadLetter or Cancelled | `Finished: dead-lettered after 5 of 5 attempts (handler_failed).` |
| `running` | Running with a live lease | `Running on node-a; lease until 10:42:05 UTC.` |
| `lease_expired` | Running, lease expired | `Lease expired at 10:41 UTC; the next claim recovers it.` |
| `cancellation_requested` | Cancellation requested, not finished | `Cancellation requested; it will not start again.` |
| `attempts_exhausted` | Attempts >= MaxAttempts while pending | `No attempts left (5 of 5).` |
| `waiting_for_dependency` | Blocked by a workflow dependency | `Waiting for step "extract" (job 1a2b…) to succeed.` |
| `not_due` | AvailableUtc in the future | `Retry scheduled at 10:45:00 UTC (in 2 min).` / `Scheduled for …` |
| `package_disabled` | Package channel disabled, or packages module off | `Package "invoice" is paused.` |
| `package_sequential_busy` | Sequential channel lease held | `Package "invoice" runs one job at a time; another is running until 10:44 UTC.` |
| `package_concurrency_full` | Running count >= MaxConcurrency | `Package "invoice" is at its concurrency limit (3/3 running).` |
| `no_live_node` | Cluster mode and no node with a fresh heartbeat | `No worker node has sent a heartbeat in the last 60 s.` |
| `no_capable_node` | Live nodes, none (non-draining) handles type/queue/package version | `No live node handles type "report" on queue "default".` |
| `all_nodes_draining` | Capable nodes exist, all draining | `Every node that can run it is draining.` |
| `ready` | None of the above | `Ready to start; 12 eligible jobs are ahead of it.` |

Times are UTC from the cluster clock. `detail` carries the structured facts (counts, limits, node names, dependency job
ids, timestamps). Job not found → 404.

Dashboard: the job details dialog gets a one-line banner, coloured by category (finished / running / waiting / blocked),
with the blockers listed under it. Text is English, like the rest of the dashboard.

## Approaches

1. **Explainer re-evaluates each claim condition separately (chosen).** A `JobExplainer` in Runner.Engine reads the job,
   its channel, its dependencies and the live nodes, and evaluates the same conditions as `Eligible`, each on its own.
   Cheap, readable, and independent of the claim path. Risk: drift from `Eligible`; mitigated by shared condition
   helpers where practical and a test per code on all three providers that checks the explainer says `ready` exactly
   when a real claim succeeds.
2. Run `Eligible` with one condition removed at a time. Always consistent, but it forces the claim predicate apart into
   composable pieces and runs many queries per request; it changes hot claim code for a diagnostic feature.
3. Record a "last skip reason" on the job during claims. Adds writes to the claim path (an anti-goal) and goes stale.

## Constraints

- Runner.Engine stays free of module references; DbQueue/Flows specifics are out of scope.
- Server-side role checks (Viewer for the GET); no audit entry for a read.
- Bounded work: one job, its dependencies, its channel, live nodes, and a capped "ahead in line" count.
- Tests on SQLite, PostgreSQL and SQL Server; no new packages.

## Left to the builder

- Exact message wording, banner styling, the cap for the "ahead in line" count.
- How node capability and package-version compatibility are read (stored capabilities JSON or the existing placement
  report logic).
