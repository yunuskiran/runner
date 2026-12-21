# Flows: durable waits, control flow, triggers, variables and child flows

## Intent

Flows are drawn in the dashboard designer. Today they cover these cases:
- run once inside one job attempt: `http`, `database`, `mail`, `compose`, `condition`, `foreach`, `fail`, `dbqueue`;
- replay checkpointed steps after a crash.

The user asked for the full set of Logic Apps-style additions:
1. delay;
2. retry policy;
3. scope / try-catch;
4. switch;
5. parallel branches;
6. wait for approval / signal;
7. triggers;
8. variables;
9. child flows.

Runner runs on several nodes. Any wait must therefore be **durable**:
- it must not hold a worker slot or a lease while waiting;
- it must survive a node restart;
- any node may continue the run.

## Goals

- Every waiting step (delay, retry back-off, approval wait, child flow) **suspends** the job:
  - the run's checkpoints are kept;
  - the job returns to Pending with a future `AvailableUtc`, without using an attempt;
  - any node resumes it and replays finished steps from checkpoints.
- New step types appear as cards in the drag-and-drop designer. Labels and messages are in English.
- Multi-node correctness:
  - suspension is a lease-fenced, atomic completion write;
  - signals and child completion wake the parent through the database, never through in-memory state.

## Non-goals and anti-goals

- No exactly-once promise for external side effects. Retries and replays stay at least once.
- No sandbox. No shell steps.
- No in-process sleeping for long waits.
- No public unauthenticated endpoint without a signature check.
- No change to immutable flow versions or pinned versions in payloads.

## Approaches

1. **Chosen: suspend the job (engine "suspend" outcome).**
   - A handler throws `JobSuspendedException(resumeAtUtc)`.
   - Completion writes, under the lease token, `State=Pending`, `AvailableUtc=resumeAt`, gives the attempt back (`Attempts-1`) and clears the lease.
   - Checkpoints already persist per step.
   - The flow interpreter replays deterministically. Only checkpointed steps have side effects; compose, condition, switch and variables are recomputed from checkpointed outputs.
   - Small engine change; every existing claim, drain, placement and retention rule still applies.
2. **A separate flow-run state machine table**, driven by its own dispatcher:
   - more visibility, but it duplicates leasing, placement and drain;
   - too invasive.
3. **Sleep inside the attempt with lease renewal:**
   - holds slots for hours and loses the wait on restart;
   - rejected (an anti-goal).

## Design

### Engine
- Add `JobSuspendedException(DateTime resumeAtUtc)` in Runner.Contracts.
- `JobStore` gets `SuspendAsync(job, resumeAt)`:
  - same fencing as completion (token and lease expiry);
  - `Attempts = Attempts - 1` (never below 0), `State = Pending`, `AvailableUtc = max(resumeAt, now)`;
  - lease and worker cleared; checkpoints kept.
  - A sequential channel lease is released as on completion.
- The Worker maps the exception to `SuspendAsync`.
- The process-mode IPC carries the same outcome.
- A suspend is not a failure. It writes a journal line "suspended until …" with no alert.
- `JobExplainer`:
  - `not_due` already covers a suspended job;
  - the journal line names the step;
  - there is no new core column, because module schema versions must stay above the core versions.
- `wake(jobId)` sets `AvailableUtc = now` for a Pending job. Signals and child completion use it.

### Interpreter rules
- **Suspend points:**
  - `delay`;
  - a retry back-off longer than 30 s (shorter back-offs wait in process);
  - `wait`;
  - `flow` (child).
- A suspend point records its checkpoint first (for example `{"resumeAt":…}`). On replay a checkpoint either:
  - is due, and the step completes; or
  - is not due, and the job suspends again.
- **Allowed placement:**
  - Suspend points are only allowed when `checkpoints` is true.
  - They are not allowed in a flow that contains a `dbqueue` receive, because receive locks do not survive a suspend. Validation rejects it.
  - Inside `foreach` with concurrency > 1 and inside `parallel`: every branch runs until it finishes or suspends, then the job suspends until the earliest resume time.
- **Variables:** `set`, `increment` and `append` are rejected inside `parallel` and inside `foreach` with concurrency > 1, so replay stays deterministic.

### New steps
- **`delay`:** `{ "seconds": n }` or `{ "until": "{{expr}}" }`. Limit: 1 s – 31 days.
- **Retry policy:** optional `retry` on `http`, `database`, `mail` and `dbqueue send`:
  - shape: `{ "count": 1–10, "interval": seconds, "type": "fixed"|"exponential", "maxInterval": seconds }`;
  - the retry counter is checkpointed;
  - after the last retry the step fails as before.
- **`scope`:**
  - shape: `actions`, optional `catch` and `finally` lists;
  - `catch` sees `error.code` and `error.action`;
  - a `fail` inside `catch` rethrows;
  - cancellation and lease loss are never caught.
- **`switch`:** `on` expression, `cases: [{ "value": …, "actions": [...] }]` (at most 20), `default`.
- **`parallel`:** `branches: [{ "name": id, "actions": [...] }]`, 2–10 branches. All run; the first failure fails the step after the others stop.
- **`wait`:**
  - shape: `{ "signal": name, "timeoutSeconds": n, "onTimeout": "fail"|"continue" }`;
  - the step output is the signal payload (at most 16 KiB).
  - **Signals:**
    - `POST /api/flows/runs/{jobId}/signals/{name}`, Operator role, audit intent first;
    - stored in a new `FlowSignals` table: JobId, Name, PayloadJson, CreatedUtc, unique (JobId, Name), first write wins;
    - wakes the job.
  - The dashboard flow run view shows a pending wait with **Approve** / **Reject** buttons. They send the signals `approve` and `reject` with `{ "by": user }`.
- **Variables:**
  - `variable` step with `op: init|set|increment|append`, `name`, `value`;
  - read as `{{ variables.name }}`;
  - at most 50 variables and 64 KiB in total.
- **Child flow:** `flow` step `{ "flow": name, "version": n, "input": {...} }`.
  - The pinned version is validated when the definition is saved.
  - It enqueues the child job with idempotency key `<parentJobId>:<path>` and parent id, then suspends.
  - A completion participant in Flows wakes the parent atomically with the child's terminal write.
  - The output is the child's result; a failed child fails the step.
  - Depth is limited to 5 levels.
- **Triggers:**
  - **Authenticated trigger:** `POST /api/flows/{name}/{version}/run`, Operator role. The body is the input, with an optional `Idempotency-Key` header.
  - **Signed webhook:**
    - endpoint: `POST /hooks/flows/{trigger}`, with no session;
    - triggers are configured by an operator under `Flows:Triggers:<name>` (`Flow`, `Version`, `SecretEnv`); the secret lives in configuration or environment, never in the definition or API responses;
    - signature header: `X-Runner-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, t + "." + body)>`;
    - signatures older than 5 minutes are refused and comparison is constant-time;
    - body limit 256 KiB;
    - the idempotency key is the signature digest, so a duplicate delivery does not start a second run.
  - **DbQueue trigger:**
    - a DbQueue subscription can name a target `flow:name@version`;
    - the relay enqueues the flow job in the same transaction that consumes the copy, so it happens exactly once inside the Runner DB;
    - DbQueue only writes a `runner.flow` job and does not reference Flows.

### Schema
- No core schema change: suspend reuses existing columns and the job checkpoint table.
- **Flows module version 12:**
  - `FlowSignals` table;
  - `Jobs.ParentJobId` is not needed, because the payload carries the parent and the participant reads it.
- **DbQueue module version 13:** `Subscriptions.TargetFlow` (nullable).
- Each version gets provider SQL for SQLite, PostgreSQL and SQL Server, plus repeatable-upgrade tests.

### Designer
- New cards: Delay, Scope, Switch, Parallel, Wait, Variable, Child flow.
- New retry panel on HTTP, Database, Mail and DbQueue cards.
- Branch containers are drawn like the existing condition and foreach containers.
- A browser check builds and saves one flow per new card.

## Verification
- Tests on SQLite, PostgreSQL and SQL Server:
  - suspend fencing (a stale token cannot suspend);
  - attempt preserved;
  - replay after suspend;
  - parallel suspend;
  - signal wake;
  - child wake participant;
  - HMAC (valid, old, bad, duplicate).
- `smoke.py`, `platform_smoke`, `cluster_smoke`: a delayed flow suspends on node A and resumes on node B after A is killed.
- `platform_browser`.

## Left to the builder
- Card styling.
- Exact log wording.
- Exponential back-off jitter (±10%).
