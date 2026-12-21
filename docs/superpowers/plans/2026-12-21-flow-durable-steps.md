# Durable Flow Steps Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add durable waits (delay, retry back-off, wait/approval, child flows), control flow (scope, switch, parallel), variables and triggers to Runner flows. Each gets a designer card.

**Architecture:**
- The engine gains a lease-fenced **suspend** outcome: the job returns to Pending at a future time and keeps its attempt.
- The flow interpreter records each suspend point as a checkpoint, then throws `JobSuspendedException`. On resume it replays from checkpoints.
- Signals and child completion wake the job through the database.

**Tech Stack:** .NET 11, EF Core (SQLite, PostgreSQL, SQL Server), xUnit, vanilla JS designer, Playwright browser checks.

**Spec:** `docs/superpowers/specs/2026-12-21-flow-durable-steps-design.md`

## Global Constraints

- UI and API text is English.
- No new NuGet packages.
- `Runner.Engine` has no reference to modules.
- Schema: Flows module version **12**; no core schema change; SQL for all three providers; repeatable upgrade.
- Suspend:
  - lease-token **and** expiry fenced;
  - `Attempts` is given back (never below 0);
  - checkpoints are kept;
  - not an alert.
- Suspend points need `checkpoints: true`. A flow that contains a `dbqueue` receive may not have suspend points.
- Variable writes are not allowed inside `parallel` or inside `foreach` with concurrency > 1.
- Side effects are at least once. No secrets, payloads or signal bodies in logs or audit.
- Limits:
  - delay 1 s – 31 days;
  - retry `count` 1–10, in-process back-off ≤ 30 s;
  - switch ≤ 20 cases;
  - parallel 2–10 branches;
  - signal payload ≤ 16 KiB;
  - 50 variables, 64 KiB in total;
  - child depth ≤ 5, child poll fallback 5 min;
  - webhook signature age ≤ 5 min, webhook body ≤ 256 KiB.
- Endpoints:
  - `POST /api/flow-runs/{name}/{version}` (Operator);
  - `POST /api/flow-runs/{jobId}/signals/{name}` (Operator);
  - `POST /hooks/flows/{trigger}` (HMAC, no session).
- Tests run on SQLite, PostgreSQL and MSSQL (`t.sh`).

## Review Focus

1. A stale worker (lost lease) suspends after another node re-claimed the job → the suspend is rejected and the job state is unchanged (Task 1 `Suspend_is_lease_fenced`).
2. A resume reaches a delay whose time has not come (an early wake by a signal or child) → it suspends again until the same time; it does not finish early (Task 2 `Delay_woken_early_suspends_again`).
3. A parallel branch suspends while another fails → the step fails; nothing is left half-suspended (Task 4 `Parallel_failure_wins_over_suspend`).
4. A webhook replays the same signed body → one run, not two (Task 6 `Webhook_duplicate_delivery_starts_one_run`).
5. A signal is sent before the flow reaches its wait → the wait completes at once when reached (Task 7 `Signal_before_wait_is_consumed`).

---

### Task 1: Engine suspend outcome

**Files:**
- Create: `src/Runner.Contracts/JobSuspendedException.cs`
- Modify: `src/Runner.Engine/JobStore.cs`, `src/Runner.Engine/Worker.cs`
- Test: `tests/Runner.Tests/StoreTests.Suspend.cs`

**Interfaces:**
- Produces:
  - `public sealed class JobSuspendedException(DateTime resumeAtUtc, string step) : Exception { DateTime ResumeAtUtc; string Step; }`
  - `Task<bool> JobStore.SuspendAsync(Job job, DateTime now, DateTime resumeAtUtc, string step, CancellationToken ct)`
  - `static Task<int> JobStore.WakeAsync(RunnerDb db, Guid jobId, DateTime now, CancellationToken ct)`: Pending jobs with `AvailableUtc > now` get `AvailableUtc = now`.

- [ ] **Step 1: Write the tests.** All of these take `Claim()` first:
  - `Suspend_returns_job_to_pending_without_using_an_attempt`: after suspend, State Pending, Attempts 0, `AvailableUtc == resumeAt`, LeaseToken null, checkpoints still loadable; the attempt journal outcome is `"Suspended"`; no alert row.
  - `Suspend_is_lease_fenced`: suspending with a changed token returns false; past lease expiry returns false.
  - `Suspend_releases_the_sequential_channel_lease`: a sequential package job; after suspend a second job of that package is claimable.
  - `Wake_moves_a_suspended_job_to_now`: `WakeAsync` → claimable at `now`. It does not touch Running or finished jobs.
  - `Worker_maps_JobSuspendedException_to_suspend`: a handler throws `JobSuspendedException(now+1h, "wait1")`; the job is Pending at that time; the log says `Suspended until HH:mm:ss UTC at "wait1"`.
- [ ] **Step 2:** `t.sh Suspend_` → expect a build failure (the type is missing).
- [ ] **Step 3: Implement `SuspendAsync`** with the same transaction shape as `CompleteAsync`'s EF path:
  - channel lock and owns-lease check for package jobs;
  - fenced `ExecuteUpdate` (`Attempts = Attempts > 0 ? Attempts - 1 : 0`);
  - `PackageConcurrency.ReleaseAsync`;
  - `FinishAttemptAsync(..., "Suspended", null)`;
  - an Information log.
  - No participants are called: a suspend is not completion.
- [ ] **Step 4: Worker.** Catch `JobSuspendedException` before the generic catch, then call `SuspendAsync` in place of `CompleteAsync`. Telemetry outcome `"suspended"`.
- [ ] **Step 5:** `t.sh "Suspend_|Wake_"` → PASS on 3 providers. Then `full.sh` → green.
- [ ] **Step 6:** Commit `engine: lease-fenced suspend outcome that keeps the attempt`.

### Task 2: Flow suspend points and `delay`

**Files:**
- Modify: `src/Runner.Flows/FlowRunner.cs`, `src/Runner.Flows/FlowDefinition.cs`, `src/Runner.Flows/FlowsModule.cs` (inject `ClusterClock?`)
- Test: `tests/Runner.Tests/FlowDurableTests.cs`

**Interfaces:**
- Consumes: `JobSuspendedException`.
- Produces:
  - in `Run`: `DateTime Now`, `void Suspend(string path, DateTime resumeAt)`, which throws the internal `FlowSuspendedSignal`;
  - `DateTime? Run.EarliestResume`;
  - at the end of `RunAsync`: if any branch suspended, `throw new JobSuspendedException(EarliestResume, firstPath)`;
  - `FlowParser`: `bool HasSuspendPoints(FlowDocument)` and the validation rules (Global Constraints).

- [ ] **Step 1: Tests** (an in-memory `JobContext` with a checkpoint dictionary, as `FlowTests` already does):
  - `Delay_suspends_then_completes_on_resume`:
    - the first run throws `JobSuspendedException` with `ResumeAtUtc == now+60s`;
    - the checkpoint `delay1 = {"resumeAt":…}` is stored;
    - a second run at `now+61s` replays the earlier `http` from its checkpoint (connector not called again) and finishes.
  - `Delay_woken_early_suspends_again`: a second run at `now+10s` throws with the same `ResumeAtUtc`.
  - `Delay_until_expression`: `{"until":"{{input.at}}"}`.
  - `Delay_validation`:
    - seconds 0 and 2678401 are rejected;
    - `checkpoints:false` with a delay is rejected ("Suspend points need checkpoints");
    - a dbqueue receive plus a delay is rejected.
- [ ] **Step 2:** `t.sh Delay_` → FAIL.
- [ ] **Step 3: Implement** `delay` in `ActionTypes`, validation, and execution:
  - checkpoint key = `path`;
  - now ≥ resumeAt → output `{"resumedAt": resumeAt}`;
  - otherwise save the checkpoint if missing and suspend.
- [ ] **Step 4:** `t.sh "Delay_|Flow"` → PASS (the existing flow tests stay green).
- [ ] **Step 5:** Commit `flows: durable delay step`.

### Task 3: Retry policy

**Files:** `FlowRunner.cs`, `FlowDefinition.cs`; Test: `FlowDurableTests.cs`

- [ ] **Step 1: Tests:**
  - `Retry_short_backoff_retries_in_process`: http fails twice then 200, `retry {count:3, interval:1}` → succeeds in one run; 3 calls.
  - `Retry_long_backoff_suspends`: `interval:120` → the first failure suspends at now+120 with checkpoint `path#retry = {"count":1,…}`; the resumed run retries once.
  - `Retry_exhausted_fails_with_original_code`: the error code is `http_status_500` after count+1 calls.
  - `Retry_exponential_caps_at_maxInterval`: back-off is `interval*2^(n-1)` ±10%, capped at `maxInterval`.
  - `Retry_validation`: count 0 and 11 are rejected; `retry` on `compose` is rejected.
- [ ] **Step 2:** FAIL → **Step 3:** implement around the leaf execution for `http`, `database`, `mail` and dbqueue `send` only → **Step 4:** PASS.
- [ ] **Step 5:** Commit `flows: per-step retry policy with durable back-off`.

### Task 4: `scope`, `switch`, `parallel`

**Files:** `FlowDefinition.cs` (the parser learns `catch`, `finally`, `cases[].actions`, `default`, `branches[].actions`; nesting is allowed for these types; depth and name rules unchanged), `FlowRunner.cs`; Test: `FlowControlTests.cs`

- [ ] **Step 1: Tests:**
  - `Scope_catch_sees_error_and_finally_always_runs`;
  - `Scope_fail_in_catch_rethrows`;
  - `Scope_does_not_catch_cancellation`;
  - `Scope_does_not_catch_suspend`: a delay inside the scope still suspends and catch does not run;
  - `Switch_runs_matching_case_or_default` (string and number values);
  - `Switch_validation` (21 cases are rejected);
  - `Parallel_runs_branches_concurrently`: two branches each wait on a `TaskCompletionSource` the other releases;
  - `Parallel_suspends_until_earliest_branch` (delays of 60 s and 30 s → resume at now+30; the next run at +31 suspends until +60);
  - `Parallel_failure_wins_over_suspend`;
  - `Parallel_validation` (1 and 11 branches are rejected).
- [ ] **Step 2:** FAIL → **Step 3:** implement:
  - `parallel` uses `Task.WhenAll` with a linked token cancelled on the first failure;
  - suspend signals are collected per branch;
  - scope output is `{"status":"Succeeded"|"Failed","error":{code,action}}`.
- [ ] **Step 4:** PASS.
- [ ] **Step 5:** Commit `flows: scope, switch and parallel`.

### Task 5: Variables

**Files:** `FlowTemplate.cs` (`variables` root), `FlowRunner.cs`, `FlowDefinition.cs`; Test: `FlowControlTests.cs`

- [ ] **Step 1: Tests:**
  - `Variables_init_set_increment_append`;
  - `Variables_replay_after_suspend` (an increment before a delay is not doubled after resume, because variables are recomputed from the start of the replay);
  - `Variables_write_in_parallel_is_rejected`;
  - `Variables_limits` (51st name or more than 64 KiB → `flow_variables_too_large`);
  - `Variables_unknown_name_fails` (`set` before `init`).
- [ ] **Step 2–4:** FAIL → implement (variables live on the run's root `FlowScope` under a lock) → PASS.
- [ ] **Step 5:** Commit `flows: variables`.

### Task 6: Triggers (run endpoint and signed webhook)

**Files:**
- Create: `src/Runner.Flows/FlowLauncher.cs`, `src/Runner.Flows/FlowWebhooks.cs`
- Modify: `src/Runner.Engine/Modules.cs` (`void MapPublicEndpoints(IEndpointRouteBuilder app) {}` on `IRunnerModule`), `src/Runner.Host/Program.cs` (call it for enabled modules, outside `/api`), `FlowsModule.cs`
- Test: `FlowTriggerTests.cs`, `scripts/smoke.py`

**Interfaces:**
- Produces `FlowLauncher.EnqueueAsync(RunnerDb db, string flow, int version, JsonNode? input, string? idempotencyKey, FlowParent? parent, CancellationToken ct) -> Task<(Job? Job, string? Error)>`. It:
  - takes the admission lock and checks capacity;
  - finds an existing job by idempotency key or inserts one with `Admission.SetOrder`;
  - validates through `FlowPayloadValidator`.
- `FlowRunRequest` gains `FlowParent? Parent` (`record FlowParent(Guid JobId, string Path, int Depth)`).

- [ ] **Step 1: Tests:**
  - `Run_endpoint_enqueues_pinned_version` (through the launcher);
  - `Launcher_respects_capacity`;
  - `Launcher_idempotency_returns_existing`.
  - Webhook (pure verifier `FlowWebhooks.Verify(secret, header, body, now)`):
    - `Webhook_valid_signature`;
    - `Webhook_old_signature_rejected` (301 s);
    - `Webhook_bad_signature_rejected`;
    - `Webhook_duplicate_delivery_starts_one_run` (the idempotency key is `hook:<trigger>:<v1 hex>`).
  - smoke.py:
    - `POST /hooks/flows/demo` with a valid signature → 202 and a job id;
    - a bad signature → 401;
    - a Viewer on `/api/flow-runs/...` → 403.
- [ ] **Step 2–4:** FAIL → implement:
  - config section `Flows:Triggers:<name>`: `Flow`, `Version`, `SecretEnv`;
  - unknown trigger → 404;
  - a missing secret → 503;
  - constant-time compare with `CryptographicOperations.FixedTimeEquals`;
  - the body limit is enforced before reading;
  - audit intent is persisted before the Operator endpoint writes, as in other Operator mutations.
- [ ] **Step 4:** PASS.
- [ ] **Step 5:** Commit `flows: run endpoint and signed webhook trigger`.

### Task 7: `wait` with signals and approvals

**Files:**
- Create: `src/Runner.Flows/Migrations/012-flow-signals.{sqlite,postgres,mssql}.sql` (`FlowSignals`: Id, JobId FK → Jobs ON DELETE CASCADE, Name ≤ 64, PayloadJson, By ≤ 200, CreatedUtc; unique (JobId, Name); MSSQL BIN2 collation on Name)
- Modify: `FlowsModule.cs` (entity and upgrade version 12), `FlowRunner.cs` (inject the DB factory), endpoints
- Test: `FlowSignalTests.cs`, `SchemaUpgradeTests` (preservation and repeatability on PG and MSSQL)

- [ ] **Step 1: Tests:**
  - `Wait_suspends_until_timeout_and_signal_wakes_it`: the signal endpoint wakes the job via `JobStore.WakeAsync`, then the resumed run outputs `{signal, payload, by}`;
  - `Signal_before_wait_is_consumed`;
  - `Wait_timeout_fail_or_continue` (`flow_wait_timeout` / `{"timedOut":true}`);
  - `Signal_first_write_wins` (a second signal → 409);
  - `Signal_payload_limit` (16 KiB + 1 → 400);
  - `Signal_for_unknown_job_is_404`;
  - `Wait_signal_names_unique_in_flow`;
  - `Flows_upgrade_12_is_repeatable_and_preserves_flows`.
- [ ] **Step 2–4:** FAIL → implement:
  - signal insert and wake in one transaction;
  - audit intent records the job id and signal name, never the payload;
  - `GET /api/flow-runs/{jobId}/waits` (Viewer) lists the pending wait names, read from the job's checkpoints, for the dashboard.
- [ ] **Step 4:** PASS.
- [ ] **Step 5:** Commit `flows: durable wait with signals and approvals`.

### Task 8: Child flows

**Files:**
- Create: `src/Runner.Flows/FlowChildParticipant.cs` (`IJobCompletionParticipant`)
- Modify: `FlowRunner.cs`, `FlowDefinition.cs` (the pinned child version must exist at registration), `FlowsModule.cs`
- Test: `FlowChildTests.cs`

- [ ] **Step 1: Tests:**
  - `Child_flow_enqueues_once_and_suspends`: two runs make one child (idempotency `<parent>:<path>`); the checkpoint holds `childId`; resume is at +5 min;
  - `Child_success_wakes_parent_atomically` (complete the child through `CompleteAsync` → the parent is available at `now`);
  - `Child_result_is_step_output`;
  - `Child_dead_letter_fails_step` (`flow_child_failed`);
  - `Child_depth_limit` (depth 6 → `flow_child_depth`);
  - `Child_wake_ignores_retry_state` (a child going to Pending/retry does not wake the parent).
- [ ] **Step 2–4:** FAIL → implement:
  - `HasWork(job)` = `job.Type == "runner.flow"` and the payload has `parent`;
  - `OnCompletingAsync` wakes on a terminal state;
  - the 5-minute fallback covers dead-letters from lease recovery, which skip participants.
- [ ] **Step 4:** PASS.
- [ ] **Step 5:** Commit `flows: child flows with completion wake`.

### Task 9: Designer, dashboard, docs and cluster checks

**Files:**
- `src/Runner.Flows/flows.js`:
  - cards: Delay, Scope, Switch, Parallel, Wait, Variable, Child flow;
  - a Retry panel on HTTP, Database, Mail and DbQueue send;
  - branch containers drawn like condition and foreach.
- `src/Runner.Host/wwwroot/app.js`: the job details dialog shows **Approve** / **Reject** for pending waits (the `/waits` endpoint, Operator only).
- `docs/flows.md`: one section per step; triggers; limits; at-least-once.
- `README.md`: API rows.
- `scripts/flows_browser.cjs` or the existing flow browser check: build and save one flow per new card, then approve a wait from the job dialog.
- `scripts/cluster_smoke.py`: a flow with `delay 5 s` starts on node A, A is killed while suspended, node B finishes it with one run.

- [ ] **Step 1:** Add the browser and cluster assertions; run them → FAIL.
- [ ] **Step 2:** Implement the UI. Use `textContent` and `createElement` only.
- [ ] **Step 3:** Browser checks PASS; `cluster_smoke` PASS on PG and MSSQL; screenshots for docs; revert unintended `docs/images`.
- [ ] **Step 4:** Full verification: `verify.sh` (3-provider tests, smoke ×3, package, platform, cluster, oidc, browsers).
- [ ] **Step 5:** Commit `flows: designer cards, approvals, docs and cluster check`.
