# Telemetry (Azure Monitor) + DbQueue Follow-ups: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Send Runner telemetry to Azure Log Analytics (through Application Insights) within the free tier, keeping only traces that matter; close the six DbQueue follow-ups.

**Architecture:** The code keeps using vendor-neutral `ActivitySource("Runner")` and `Meter("Runner")`. The Host adds the Azure Monitor exporter, enabled only by config. A processor buffers each job's spans and exports them only if the job **failed or was slow**. Queue health is published as OTel gauges, not as a new screen.

**Tech Stack:** .NET 11, OpenTelemetry 1.20.x (no runtime/ASP.NET Core instrumentation exported), `Azure.Monitor.OpenTelemetry.Exporter`, EF Core (PG/MSSQL/SQLite), xUnit, Playwright.

**Spec:** the conversation of 2026-12-19, summarised under Decisions below.

## Decisions (from the conversation)
- **Destination: Azure Log Analytics through workspace-based Application Insights.** Target the free tier (~5 GB/month, 31 days retention).
- **Exporter:** `Azure.Monitor.OpenTelemetry.Exporter` (not the distro). OTLP stays as an option. No file or Fluent Bit output, no DB telemetry, no compression.
- **Traces: only failed or slow jobs.** Successful, fast jobs leave only metrics.
- **Alerting: out of scope for now.** The existing dead-letter webhook stays unchanged.
- **Only Runner jobs and what belongs to them go to LAW:** job traces (failed or slow), `Meter("Runner")` job and queue metrics, and Warning+ logs. **No CPU, memory, GC, runtime or ASP.NET Core metrics, and no HTTP request telemetry.**

## Global Constraints
- **The connection string comes only from the environment** (`APPLICATIONINSIGHTS_CONNECTION_STRING` / `Telemetry:AzureMonitor:ConnectionString`). It is never committed or written to logs.
- **Telemetry must not carry payloads, message bodies, SQL, script source or secrets.** Only IDs, types, counts, durations and error codes.
- **Telemetry never blocks or fails a job.** When the exporter is unavailable, data is buffered briefly and then dropped.
- **No production dependency on Runner.Engine for Azure:** the Azure package is referenced only by Runner.Host.
- Preserve lease fencing, at-least-once semantics and the existing IPC limits. Build Release with warnings as errors; run tests on SQLite, PG and MSSQL.

## Review Focus
1. Exporter enabled with an invalid or empty connection string → the host still starts, logs one warning and runs jobs.
2. A job that runs for hours, or a burst of thousands of jobs → the per-job span buffer is capped (`MaxSpansPerJob` = 256, `MaxBufferedJobs` = 1000). Over the cap, spans are dropped, never memory growth.
3. The dashboard polls every 15 s and probes hit `/health/*` → none of it is exported, because HTTP request telemetry is not exported at all (otherwise the 5 GB fills quickly).
4. A failed job in process mode → its child spans arrive under the same trace as the parent's `job.execute`.
5. Flow lock renewal after the lease is lost → renewal stops and the run does not settle stale messages.

---

## Part A: DbQueue follow-ups (one PR)

### Task A0: Agent guard rails
**Files:** `AGENTS.md`, create `.claude/settings.json`
- [ ] `AGENTS.md`: add "Never add a NuGet package (or a package to any manifest) without the user's explicit approval in the conversation."
- [ ] `.claude/settings.json` `permissions.deny`: reading or editing `.env` / `.env.*`, and `dotnet add … package`. Verify it parses as JSON. Commit.

### Task A1: Log noise and TTL UI
**Files:** `src/Runner.DbQueue/DbQueueModule.cs`, `DbQueueRelay.cs`, `DbQueueSessions.cs`, `DbQueueStore.cs`, `queues.js`; test `tests/Runner.Tests/DbQueueSchemaTests.cs`
- [ ] Failing test: `Dbqueue_queries_do_not_log_unordered_row_limit_warnings` captures EF `RowLimitingOperationWithoutOrderByWarning` (10102) during module probe + maintenance + relay cycle → expect 0.
- [ ] Add `OrderBy` on primary keys / `ExpiresUtc` to the limited queries. Run the test → PASS.
- [ ] In the create form, TTL becomes "0 = none" like the editor (`min="0"`, empty is also accepted as 0). Extend `dbqueue_browser.cjs` to create with 0.
- [ ] Commit.

### Task A2: Bulk dead-letter operations
**Files:** `DbQueueEndpoints.cs`, `queues.js`; test `DbQueueApiTests.cs`
- **API (Operator):** `POST /api/queue-ops/{name}/deadletters/requeue-all` and `DELETE /api/queue-ops/{name}/deadletters`. Both process **at most 1000 rows per call** and return `{processed, remaining}`.
- [ ] Failing tests: `Requeue_all_moves_message_dead_letters_back_in_batches`, `Purge_dead_letters_leaves_other_queues_untouched`, `Bulk_dead_letter_routes_require_operator`.
- [ ] Implement with set-based updates and delete; the audit entry has `{queue, action, processed}`. Topic delivery jobs are retried through the existing admission check.
- [ ] Add "Requeue all" and "Delete all" (with confirmation) to the UI and the browser check. Commit.

### Task A3: Flow lock renewal
**Files:** `src/Runner.Flows/FlowRunner.cs`; test `DbQueueFlowTests.cs`
- **Behaviour:** while a flow run holds received messages, a background loop calls `dbqueue.renewLock` (and `dbqueue.renewSessionLock` for sessions) **every LockSeconds/2**. It stops at the end of the run or when a renewal returns `dbqueue_lock_lost`.
- [ ] Failing test: `Flow_run_longer_than_the_lock_keeps_its_messages` (lock 5 s, step waits 12 s) → message is not redelivered and is completed once.
- [ ] Failing test: `Flow_lock_renewal_stops_after_lock_lost`.
- [ ] Implement, then update `docs/flows.md` (remove the "flows do not renew locks" warning). Commit.

### Task A4: Queue health gauges
**Files:** create `src/Runner.DbQueue/DbQueueMetrics.cs`; test `DbQueueMetricsTests.cs`
- **Gauges** on `Meter("Runner")`: `runner.dbqueue.ready`, `runner.dbqueue.deadletter`, `runner.dbqueue.oldest_ready_age` (s). Tag: `queue`.
- **Load: one grouped query, cached for 60 s**, at most 200 queues. A collection must not hit the DB on every export.
- [ ] Failing test with `MeterListener`: `Queue_gauges_report_counts_and_oldest_age_per_queue`.
- [ ] Implement and register in `DbQueueModule`. Commit.

### Task A5: MSSQL relay/completion stress test
**Files:** test `DbQueueSessionTests.cs` (`[ServerFact]`)
- [ ] `Relay_and_completion_run_concurrently_without_deadlocks`: a session topic with 200 messages, 4 relay loops and 8 completing workers in parallel for ~20 s. Expect **0 SQL errors 1205 / 40P01** and every copy delivered exactly once.
- [ ] Verify it fails when the old Jobs read is reintroduced in `TakeSessionAsync` (temporary local revert, not committed). Commit.

---

## Part B: Telemetry (separate PR)

### Task B1: Azure Monitor exporter behind config
**Files:** `src/Runner.Host/Runner.Host.csproj` (+ lockfile), `Program.cs`, create `src/Runner.Host/TelemetrySetup.cs`; test `tests/Runner.Tests/TelemetrySetupTests.cs`
- **Config:** `Telemetry:AzureMonitor:Enabled` (default **false**), connection string from env. Service name `runner`; `service.instance.id` = node name.
- [ ] Failing tests: `Azure_exporter_is_off_by_default`, `Invalid_connection_string_does_not_stop_the_host` (host builds, warning logged).
- [ ] Implement `TelemetrySetup.Configure(builder)` and move the current OTel block there. Commit.

### Task B2: Export only job telemetry
**Files:** `TelemetrySetup.cs`; test `TelemetrySetupTests.cs`
- **Metrics: only `Meter("Runner")`** (`runner.jobs.*`, `runner.dbqueue.*`). Remove `AddRuntimeInstrumentation()` and the ASP.NET Core metrics; drop the `OpenTelemetry.Instrumentation.Runtime` package reference (and its lockfile entries).
- **Traces: only `ActivitySource("Runner")`.** Remove `AddAspNetCoreInstrumentation()` from tracing, so no HTTP request, health or polling spans exist.
- **Logs for export: Warning and above.** Job logs stay in the DB as today.
- [ ] Failing tests with in-memory exporters: `Only_runner_metrics_are_exported` (no `process.runtime.*`, `dotnet.*`, `http.server.*` instruments) and `Http_requests_produce_no_exported_spans`.
- [ ] Implement. Commit.

### Task B3: Keep only failed or slow job traces
**Files:** create `src/Runner.Host/JobTraceFilter.cs`; modify `src/Runner.Engine/Worker.cs` (tags only); test `JobTraceFilterTests.cs`
- **`job.execute` gets tags:** `runner.job.id`, `runner.job.type`, `runner.job.attempt`, `runner.outcome`, `runner.error_code`.
- **`JobTraceFilter : BaseProcessor<Activity>`** buffers a trace's spans until its `job.execute` root ends. It exports only if outcome ≠ Succeeded **or** duration ≥ `Telemetry:SlowJobSeconds` (default **30**, per-type override `Telemetry:SlowJobSecondsByType:{type}`). Caps as in Review Focus #2.
- [ ] Failing tests: `Successful_fast_job_trace_is_dropped`, `Failed_job_trace_is_exported_with_all_spans`, `Slow_job_trace_is_exported`, `Buffer_caps_drop_spans_instead_of_growing`.
- [ ] Implement. Metrics (`runner.jobs.finished`, `runner.jobs.duration`) stay unfiltered. Commit.

### Task B4: Child process spans over IPC
**Files:** `src/Runner.Engine/IsolatedExecutor.cs`; test `HostOperationTests.cs`
- **Mechanism:** the parent passes `traceparent` in `ChildRequest`. The child sends finished spans as `ChildMessage("span", json)`: name, start, duration, status, tags limited to the allowed list. **At most 256 spans per attempt**, within the existing line limit. The parent recreates them under `job.execute`.
- [ ] Failing test: `Process_mode_spans_join_the_parent_trace`. Implement. Commit.

### Task B5: Docs and verification
- [ ] Document in README and `docs/platform.md`: setup (workspace-based App Insights, env var), the cost controls (failed/slow filter, job telemetry only, Warning+, recommended LAW daily cap) and 3 sample KQL queries (failed jobs, slow job types, queue dead-letter growth).
- [ ] Full build, tests on 3 providers, `smoke.py`, `cluster_smoke.py` on PG/MSSQL, `oidc_smoke.cjs`, browser checks. **Do not claim the 5 GB will suffice:** document how to check volume in LAW (`Usage` table).

## Order
**A0 → A5 (PR 1), then B1 → B5 (PR 2).** A4's gauges reach App Insights automatically after PR 2.
