# Cluster operations

This release adds schema version 6. Stop **all** hosts, back up the database and run the published CLI with the deployment identity:

```bash
dotnet Runner.Host.dll --upgrade-platform
```

The command applies core versions 2–7 and 13–20 and then module versions (8 and 12: flows, 9: integration, 10: scripting function registry, 11: dbqueue), preserves existing definitions/jobs/packages, initializes existing channels with unlimited parallel capacity unless already sequential, and can be rerun. New installations use `--initialize`. Runtime identities need DML privileges; upgrades need a separate DDL identity. Rollback uses the backup and matching application version. Do not mix old and new hosts: older versions do not enforce placement, drain, cluster limits or workflow dependencies.

## 1. Server inventory and drain

Every execution host registers a unique process ID and its configured instance name, OS/architecture, resource **names**, tags, queues, handler types, concurrency and active count. API-only hosts do not advertise worker capacity. The dashboard's **Worker servers** section shows online/stale status and drain progress; `GET /api/nodes` returns up to 200 recent nodes. A heartbeat defaults to 10 seconds. The dashboard marks a node offline after three heartbeat periods plus five seconds; this status does not replace individual job leases.

```bash
export Runner__InstanceName=worker-a
export Runner__Concurrency=8
export Runner__Tags__0=finance
export Runner__Queues__0=default
export Runner__Queues__1=finance
```

An administrator can `POST /api/nodes/{id}/drain` with `{"enabled":true,"deadlineSeconds":300}`. The shared drain flag is checked in SQL during claims, including before the next local heartbeat. Running jobs continue to renew/finish. The node acknowledges the request on its heartbeat and becomes `Drained` after its active count reaches zero. At the deadline it cancels remaining work; cancellation-ignoring DLL/script children are terminated by the process executor. Remaining attempts can retry on peers. `{"enabled":false}` resumes claims. Scheduling and alert delivery can continue on a drained host; drain controls job execution capacity. Shutdown cancels work and leaves unfinished ownership for lease recovery; use drain before a planned restart.

A new process gets a new ID. A replacement is not automatically drained because the previous process was drained. Older node records are retained for investigation; the endpoint bounds its result set.

## 2. Manifest and placement

Add a root `runner.manifest.json` beside the files uploaded through the dashboard. It becomes part of the immutable archive and its SHA-256 digest:

```json
{
  "schemaVersion": 1,
  "minimumHostVersion": "1.0.0",
  "minimumSdkVersion": "0.1.0",
  "operatingSystems": ["linux"],
  "architectures": ["x64", "arm64"],
  "requiredResources": ["connection:Warehouse", "application:Reconcile"],
  "requiredTags": ["finance"],
  "payloadSchema": {
    "type": "object",
    "required": ["customer"],
    "properties": {
      "customer": { "type": "string", "title": "Customer", "maxLength": 40 },
      "copies": { "type": "integer", "minimum": 1, "maximum": 5, "default": 1 }
    }
  }
}
```

`payloadSchema` is optional. When present, the dashboard draws a form for the selected version (the JSON box stays available and in step with it), and the server checks every job, schedule and workflow payload when it pins that version. A payload that does not match is refused with 400 and a message naming the field, never its value. Jobs that were already queued are not rechecked.

The schema is a flat JSON Schema subset:

- Root: `type: "object"`, `properties` (at most 50), `required`, `additionalProperties` (true or false), `title`, `description`.
- Property types: `string`, `integer`, `number`, `boolean`, with `title`, `description`, `default` and `enum` (not for `boolean`).
- Strings: `minLength`, `maxLength`, `format` (`date` or `date-time`). Numbers: `minimum`, `maximum`.

Installation refuses any other keyword instead of ignoring it, so a rule that is accepted is a rule that is enforced.

Absent requirements mean any supported node. Packages without a manifest keep that behavior. `minimumHostVersion` and `minimumSdkVersion` are semantic numeric compatibility versions, independent of database schema version. This release advertises host `1.0.0` and SDK `0.1.0`. Resource/tag comparisons are case-sensitive. A resource entry declares availability, not an authorization boundary or a connectivity check; workers still need permissions and connectivity to the underlying system.

Workers cache **metadata**, refresh only when the shared registry marker changes, and filter compatible package versions before claiming. They do not download archives to calculate placement. The supported placement registry is bounded to 10,000 installed versions. A version with no matching node stays pending without consuming attempts. Its dashboard compatibility action and `GET /api/packages/{id}/versions/{version}/placement` explain each node's missing capabilities. Offline/draining status is also returned and must be considered when selecting usable capacity. An API-only installation host must still be able to inspect the package's managed assemblies; native dependencies and OS-specific business behavior require validation on their target platform.

## 3. Identity, roles and audit

The existing `Security__ApiKey` remains a bootstrap administrator key. Named keys support automation with separate identities/roles:

```bash
# Supply values from a secret manager, not committed settings.
export Security__ApiKeys__observer__Role=Viewer
export Security__ApiKeys__observer__Key="$RUNNER_VIEWER_KEY"
export Security__ApiKeys__dispatcher__Role=Operator
export Security__ApiKeys__dispatcher__Key="$RUNNER_OPERATOR_KEY"
```

Use the same key/session configuration across replicas. Keys require at least 32 characters and unique values. The same named key can sign in through the login form. An organization identity provider uses standard OIDC authorization code with PKCE:

```bash
export Security__Oidc__Authority=https://identity.example.com/your-tenant
export Security__Oidc__ClientId=runner-dashboard
export Security__Oidc__ClientSecret="$RUNNER_OIDC_CLIENT_SECRET"
export Security__Oidc__RoleClaimType=roles
export Security__Oidc__AdminRole=runner-admin
export Security__Oidc__OperatorRole=runner-operator
export Security__Oidc__ViewerRole=runner-viewer
```

Register the HTTPS callback `/signin-oidc` with the provider and emit the configured role claim in the ID token. `/auth/login` starts organization sign-in. Signature, issuer, audience, nonce, state and PKCE are validated by the ASP.NET Core OIDC handler. Tokens are not saved in the session cookie. Only explicitly mapped roles receive access. Local HTTP discovery/correlation cookies are permitted only in Development; production requires HTTPS. Share and protect the cookie key ring across replicas.

| Role | Permissions |
| --- | --- |
| Viewer | Read jobs/results/logs, reports, resources, packages/functions, schedules, workflows and nodes. |
| Operator | Viewer plus submit/cancel/retry jobs, create/delete schedules, create workflows, start and signal flow runs, and acknowledge/redeliver alerts. Executes already registered trusted business code. |
| Admin | Operator plus install/activate/configure packages, register/enable/disable source, drain/resume nodes and read audit records. |

`GET /api/session` returns the current identity/roles. The UI disables unauthorized mutation controls; the server enforces permissions independently. `Security__SessionVersion` defaults to `1`; rotate it consistently on all replicas to revoke older cookies on their next request. API key rotation alone does not revoke cookies. Shared keys identify the key owner, not individual humans; use OIDC for personal attribution.

Every authenticated API mutation and denied authorized-role check persists an audit **intent before execution**, then its HTTP outcome, actor, authentication source, trace ID, safe resource location and selected non-secret change metadata. `GET /api/audit?page=0` is admin-only. Source, payloads, SQL, credentials and process arguments are not copied to the audit table. Package history also records before/after mode and concurrency limits. A crash can leave an incomplete intent; audit completion is not the same transaction as every business mutation. Audit records are retained independently of job retention; export them to the organization's protected audit system and define retention there.

## 4. Process execution

`Execution__Isolation=Process` is the default for dashboard DLLs and Roslyn functions. `InProcess` is an explicit compatibility option for trusted plugins requiring host-only DI services. Legacy configured handlers and built-in database/process handlers keep their existing execution paths.

For each package/function attempt the parent starts the published host with an internal child mode and passes a bounded request over redirected stdin. The child starts **before** web hosting: it does not construct RunnerDb, authenticate operators, or inherit the parent's API keys, OIDC secrets or primary storage connection string through its environment. Only configured business-operation resources are passed privately for `Db`/`Apps` support. Their credentials remain trusted-code-accessible. Process isolation is enabled for executions; package inspection and source validation/compilation also involve the control plane, so uploaded code must remain trusted. Supported child services include logging, `DatabaseCommands`, `ApplicationCommands` and operation options; arbitrary host-only constructor dependencies are unavailable in process mode.

Bounded protocol messages carry business logs/results back to the parent's fenced journal writer. Exceptions/exit/crashes fail an attempt without exiting the worker host. On timeout, lease loss or shutdown the parent requests cooperative cancellation, allows up to two seconds, then kills the process tree and reaps the direct child. An EOF watchdog terminates the child if its parent dies. Explicit plugin ILogger Information/Warning/Error messages use the same bounded centralized sink. Standard console output is discarded; use `JobContext.WriteLogAsync`, `ReportResult`, or the script `Log` helper. No automatic main DB/key exposure is needed for business code.

This is crash/lifecycle isolation for **trusted** code, not a security sandbox. Children run under the same OS identity and retain its filesystem/network permissions; trusted code could deliberately escape process-tree tracking or inspect host files. Use OS/container isolation and distinct identities before accepting untrusted code. External effects remain at least once and require destination idempotency/fencing.

## 5. Queue policy and backpressure

Job submission accepts `queue` (default `default`, ASCII letters/digits/`._-`, up to 64 characters) and `priority` from `-10` to `10`. A node claims only its configured queues. Higher priorities move effective ordering time earlier by one minute per priority point. Waiting jobs therefore age past newly arriving high-priority work within a bounded 20-minute priority difference; this is not strict FIFO or equal resource allocation. Delayed jobs are still ineligible before their due time.

A package's activation request can include `{"maxConcurrency":3,"setLimit":true}` in addition to its existing version, enabled flag, revision and mode. `null` with `setLimit:true` removes the limit. Parallel packages enforce that valid running-lease count across all nodes/versions through the short channel-row lock. Sequential mode still allows only one valid lease. Changing mode **or** limit requires active leases to drain. The dashboard edits both policies. SQL excludes full/disabled/incompatible packages before the bounded candidate set, so a large blocked backlog cannot hide unrelated eligible work.

`Runner__MaxPendingJobs` defaults to 100,000 and bounds **outstanding** pending/running/blocked jobs, despite the setting name. API enqueue, workflow enqueue and scheduled enqueue share a short admission-row transaction and indexed outstanding-count check. Configure the same capacity limit on all participating hosts. Capacity is not consumed again by a retrying running attempt. Schedules remain due when capacity is full. API replay of an existing idempotency key does not require a new slot. An additional per-API-node token bucket permits 120 immediate job/workflow submissions and refills 60 per minute; it returns 429 with no unbounded HTTP waiting queue. Outstanding-capacity rejection returns 409. This admission count adds bounded database work per submission; benchmark realistic queue sizes.

## 6. Calendar scheduling

Create schedules through the dashboard or existing API:

```json
{
  "type": "sample.echo",
  "payload": {},
  "cron": "0 9 * * 1-5",
  "timeZoneId": "Australia/Sydney",
  "misfirePolicy": "Coalesce"
}
```

Cron uses **five fields**, minute resolution, via the small Cronos expression library; it is not a scheduler/storage engine. An absent cron keeps fixed intervals of 10 seconds or more. Time zones use IDs recognized by the installed .NET/OS tzdata. DST behavior follows Cronos: nonexistent local times move to the next valid time, fixed-time occurrences do not repeat in a fall overlap, and interval expressions preserve interval semantics. Keep tzdata current and test business calendars.

- `Coalesce` advances from now and emits one overdue occurrence.
- `Skip` advances from now and drops occurrences more than 60 seconds late.
- `CatchUp` advances from the previous occurrence and emits at most **one per schedule per scheduler cycle**, within the 50-schedule batch. Backlog drains gradually.

### Every few days or weeks, and working days

A schedule can have a `rule` instead of `cron`. The dashboard offers it as **Calendar rule**, and for applications directly under **Repeat**.

| Rule | Meaning |
|---|---|
| `{"every":"day","count":3,"time":"09:00","from":"2027-01-04"}` | Every third day, counted from that day |
| `{"every":"week","count":2,"time":"09:00","from":"2027-01-04","days":[1,5]}` | Monday and Friday of every second week. Weeks start on Monday; 0 is Sunday |
| `{"every":"workday","count":-1,"time":"18:00"}` | Last working day of the month; `1` is the first, `-2` the second to last. A month without that day is left out |

![Last working day of the month](images/application-timetable.png)

`holidayCalendar` names a calendar from [Set up](set-up.md#holidays-and-days-off). A schedule of any kind does not run on its days off. The day is the local day in the schedule's time zone. Without a calendar, working days are Monday to Friday. Daylight saving works as for cron.

### If the previous run has not finished

`overlapPolicy` decides what happens when a run is due and the job of the previous one is still open. Waiting for a retry counts as open.

| Policy | Effect |
|---|---|
| `Skip` | The run is left out and shown in the history. It raises no deadline alert. The dashboard's choice for new schedules |
| `Wait` | The run starts as soon as the previous one has ended. Runs that became due in the meantime are made up according to the missed-run policy, so `Skip` is not possible there |
| `Allow` | Both run. The default of the API and of existing schedules |

![Calendar rule and overlap choice in the editor](images/schedule-rule.png)

**Run now** follows the same rule and answers 409 while a run is open. The decision is made in the database, so it holds on a cluster. It covers the latest job of the schedule: retrying an older failed job by hand is not held back.

### Names, edits, pause and run now

A schedule has an optional `name` (up to 120 characters). **Open** in the dashboard, or `GET /api/schedules/{id}`, shows its next five occurrences and its recorded runs. Editing sends the `revision` that was read; if someone else changed the schedule first, the server answers 409 and changes nothing. A pause stops new dispatches only: jobs already queued continue. A resumed schedule starts at its next future occurrence and does not make up for the time it was paused. **Run now** queues one job and leaves the timetable alone.

Each dispatch records a run in the same transaction as its job. Runs outlive the job: after job retention the result shows as removed, and runs themselves follow the retention period.

### Start another schedule when one ends

In a schedule, choose what follows under **When it succeeds, start** and **When it fails for good, start**. No flow has to be designed.

![A schedule with follow-ups](images/schedule-followup.png)

- "Fails for good" means that no attempt is left, including a run whose server was lost. A cancelled run starts nothing.
- The next schedule also starts when it is paused. For one that should only follow others, choose **No timetable** under **Repeat**.
- It takes over the day and the file of the run before, so "yesterday" means the same day even after midnight.
- Its own choice for overlapping runs applies. With **Leave the next run out**, a follow-up is left out while a run is open; with **Start it when the previous one ends**, one follow-up waits.
- **Run now** and a retry of the failed job are followed as well. Days of a range that run again are not.
- Schedules cannot start each other in a circle, and one that another schedule starts cannot be deleted before that is changed.

The decision and the new run are saved together, so a crash neither loses nor repeats a follow-up. In the API the fields are `onSuccessId` and `onFailureId`; leaving them out when editing removes the link. For steps that pass results on, use [workflows](#7-dependency-workflows) or [flows](flows.md).

### Start when a file arrives

An administrator chooses a folder and a schedule under [Set up](set-up.md#start-when-a-file-arrives); every new file starts one run. The run history shows the name of the file.

![Runs started by files](images/file-runs.png)

To hand the file to the application, choose **Arrived file** instead of **Fixed value** next to a parameter. The stored text is `{file:path}`, `{file:name}`, `{file:stem}` (name without extension) or `{file:folder}`; it also works in extra arguments and in other job types, but not inside an SQL command, only in its parameters. A schedule that uses it has no timetable and cannot be started by hand, because there would be no file. When [several files start one run](set-up.md#several-files-in-one-run), `{file:names}` and `{file:paths}` hold all of them with `;` in between; a follow-up schedule receives them too.

### Maintenance

**Maintenance** in the Schedules panel names a time in which Runner starts nothing, on all servers.

![Maintenance](images/maintenance.png)

- Running jobs finish. Everything else waits: schedules, **Run now**, retries, single jobs and the next steps of flows.
- At the end each schedule follows its **Missed runs** setting: one run for all missed ones (`Coalesce`), none (`Skip`) or all of them (`CatchUp`).
- Deadlines do not count this time, and no missed-run alert is raised during it.
- **End now** finishes it early. The dashboard shows a notice while it lasts, and the details of a waiting job say so.

At most 31 days each. Planning and ending need the Operator role and are audited. API: `GET`, `POST` (`{"from":"2026-12-24T22:00:00Z","to":"2026-12-25T02:00:00Z","note":"Updates"}`, without `from` it starts now) and `DELETE /api/maintenance/{id}`.

### Alert when a run is missed

`deadlineSeconds` (60–86400) raises one `schedule_missed` alert when a due run has not **succeeded** within that time, whether it failed, is still waiting, or was never dispatched. Alerts use the normal inbox and webhook outbox; the body carries `scheduleId`. Only the elected scheduler node checks deadlines. If no node runs at all, nobody can raise the alert, so also set up an [outside monitor](set-up.md#notice-when-runner-itself-stops).

Schedule advancement and the pinned job insert remain one transaction; competing/stale schedulers use compare-and-swap. Cron is calculated only for due schedules. There are no per-schedule timers, polling loops or persisted tick rows. Schedule dispatch resolution also includes `Runner__SchedulerSeconds` (default 5 seconds) and worker discovery latency.

### Never at the same time

Two different schedules may use the same thing, such as one database. Give both the same label under **Never at the same time as others with this label**, for example `Logo database` (`resource` in the API, also for single jobs and workflow steps). Of all jobs with one label, only one runs at a time, on all servers together.

- The others wait and start when it ends. Their details say who is in the way: *Waiting for "Logo database": "Load orders" is using it now.*
- The order is the usual one: priority, then age. Upper and lower case count, so pick the label from the list.
- If a server stops, the label is free again when the lease of its job has ended.
- A flow that waits for a time or a signal does not hold its label meanwhile.
- A schedule's own runs are a separate setting: **If the previous run has not finished**. A new label counts for jobs created from then on.

### The same error again

When a run of a schedule has failed for good, its details say how often the same error came before, and what helped:

> Seen before: 6 times in the last 90 days, always on Monday.
> What helped: Restarted the backup server (ayse, 12/7/2026, 8:14:02 AM)

![Seen before, and what helped](images/job-history.png)

- Write under **What helped?** what you did; operators can. The newest note is shown the next time, and it is part of the e-mail or Teams message. Do not write passwords into it.
- Two errors are the same when they have the same code and the same main line in the log, without its numbers. Runner stores only a fingerprint of that line.
- A day is named only after failures on three different days, and only if the schedule also runs on other days.
- This is kept for 400 days, longer than jobs and logs.

### Warn before a result is late

**Result needed by** (`readyBy`, `HH:mm` in the schedule's time zone) warns while there is still time. Runner adds up the usual duration of everything that has to happen before the result is there, also of the schedules that [start this one](#start-another-schedule-when-one-ends):

> Nightly report will be late. Expected at 06:25, needed by 06:00. Not finished yet: "Load orders", "Nightly report" (usually 40 min together)

- Set it on the last schedule of a chain. The first one may have a timetable, or start with a file; before it is due, nothing is late.
- The usual duration is the median of the last 20 successful runs, with their retries. At least three are needed for every schedule on the way; until then Runner says nothing.
- A run that takes longer than usual, jobs that wait for a free slot, retries and [maintenance](#maintenance) move the expected time. If a schedule on the way fails for good, the warning says that the result will not come.
- There is one `will_be_late` alert for each day. Recipients who chose missed runs get it. It is an estimate: the result may still be in time.
- A file or another start that never happens cannot be estimated. For that, use the [alert when a run is missed](#alert-when-a-run-is-missed) or a schedule with a timetable.

The elected scheduler looks once a minute while a result is expected and at most every 15 minutes otherwise. The expected time is shown when you open the schedule.

### Warn about unusual runs

A program can end with "succeeded" although it did nothing: the input was empty, a query matched no rows, an exception was swallowed. Tick **Warn about unusual runs** on a schedule (`watchUnusual`) and Runner learns what its successful runs usually do. After 10 usual runs it compares each new one and raises an `unusual_run` alert when it clearly differs. There are no rules to write.

![An unusual run with its reason](images/unusual-run.png)

| Compared | Known for |
|---|---|
| Duration, without the waiting time of flows | every job |
| Log lines, warnings, and a warning text never seen before (numbers, dates and IDs are ignored) | every job |
| SQL commands (SqlClient, Npgsql, any Entity Framework provider) and HTTP requests | applications with **Collect its log messages and trace** |
| Your own numbers, for example rows imported | plugins and handlers that report them |

- The reason is a sentence: *Ran 2 SQL commands; usually 331 to 340*. It appears in the run history and in the job log. The job stays **Succeeded** and is not repeated.
- **This was normal** in the run history closes the alert and lets later runs look like this one. A new warning is reported once.
- A value counts as unusual when it is outside everything seen so far, at least three times lower or higher than the median, and far outside the usual spread. A count that was never zero and now is zero always counts. Small or gradual changes are not reported, and neither is a run whose result is wrong but whose size is normal.
- The newest 200 runs of each schedule are kept for this, independent of `Runner__RetentionDays`, so weekly and monthly schedules can learn too. Only counts and fingerprints of warnings are stored. Switching the option off deletes them; switching it on again starts a new learning phase, which is useful after the work has changed.

A plugin or handler reports its own numbers (at most 20, not negative):

```csharp
await context.InvokeHostAsync!("run.measure", """{"measures":{"rows imported":1250}}""", cancellationToken);
```

### Dates that change with the day

A daily report usually wants "yesterday", not a fixed date. Next to every parameter of an application, choose **Yesterday**, **Previous working day**, **First day of last month** and so on instead of **Fixed value**, and pick how the date is written. The application receives an ordinary text such as `23.12.2026`.

![A parameter with a changing date](images/date-parameter.png)

- The date is counted from the day of the occurrence in the time zone of the schedule, not from the moment the job runs. A run that starts late, a retry and a `CatchUp` run therefore work with the right day. With `Coalesce`, one run makes up for all missed ones and takes the newest day.
- **Previous working day** uses the holiday calendar of the schedule, or Monday to Friday without one.
- The date is written into the job when it is created, so the job shows exactly what the application received.

Behind the screen the value is `{date:yesterday}` or `{date:yesterday|dd.MM.yyyy}`. It works inside any text value of the payload of every job type, for schedules, single jobs and workflow steps: `today`, `yesterday`, `tomorrow`, `today-N`, `previous-workday`, `week-start`, `last-week-start`, `last-week-end`, `month-start`, `month-end`, `last-month-start`, `last-month-end`, `year-start`. Formats use `y`, `M`, `d` and separators. Single jobs and workflow steps take the day from their `timeZoneId` (default UTC). Unknown names are refused when saving. SQL text is never changed: use a parameter.

### Run a range of days again

A mistake was corrected and the first half of December must be calculated again: open the schedule, choose **Run again for a range of days**, enter the first and last day and press **Show the runs**. Runner lists every day with the values it will use; nothing starts before you confirm.

![Days that run again](images/run-days.png)

- Each day is a separate run, oldest first, and the next one starts when the one before has ended. A failed day does not stop the others; it stays visible and can be retried.
- Only days on which the schedule runs are taken, unless you tick the other days too. At most 100 runs can be requested at once, and only one range per schedule at a time.
- Unless the schedule allows overlapping runs, a normal occurrence that becomes due meanwhile waits for the current day and then goes first.
- **Stop after the current day** gives up the rest.
- At least one parameter must hold a changing date. Otherwise every run would do the same work, and Runner says so.

API: `GET /api/schedules/{id}/days?from=2026-12-01&to=2026-12-15` shows the runs, `POST` with `{"from":"2026-12-01","to":"2026-12-15"}` starts them and `DELETE` stops the rest. Starting and stopping need the Operator role and are audited.

### What changed since it last worked

When a run of a schedule fails, Runner compares it with the last successful run and names the differences. This needs no setting and no change in the application.

![What changed before a failure](images/what-changed.png)

| Compared | Example |
|---|---|
| Program and the files next to it (`.exe`, `.dll`, `.config`, `appsettings*.json`, files named in fixed arguments) | *DailyReport.exe changed (1.4.0.0 → 1.5.0.0)*, *appsettings.json changed* |
| Parameters, setup of the application, stored connections and secrets | *Parameter Report:Branch changed*, *The stored value "ERP" was changed* |
| Server, operating system, plugin version | *Ran on another server (SRV1 → SRV2)* |

- The list is in the job details, in the run history and in messages to alert recipients. It says that something changed, never what is in it: only names, versions and fingerprints are stored.
- *Nothing that Runner can see* is an answer too: then look at the data and the systems the job uses.
- A difference is a hint, not a proof. Files in subfolders, files over 32 MB with the same size, and changes inside databases or web services are not noticed. Files are compared for applications; other job types compare parameters, server and version.
- A parameter with a changing date does not count as changed.

## 7. Dependency workflows

`POST /api/workflows` atomically creates 1–100 named steps and validates unique keys, existing dependencies, duplicate edges and cycles before insertion. The normal HTTP body limit still applies. Every step uses the same job payload validation, package version pinning, queue, priority, attempts and available time as standalone work. Step-specific idempotency keys are rejected; keep the returned workflow/job IDs and apply external operation idempotency normally.

```json
{
  "name": "invoice-pipeline",
  "steps": [
    { "key": "prepare", "job": { "type": "sample.echo", "payload": {} } },
    { "key": "deliver", "dependsOn": ["prepare"], "job": { "type": "sample.echo", "payload": {} } }
  ]
}
```

Root steps are pending; other steps are `Blocked`. A child becomes eligible only after **every** parent succeeds and its own delay has elapsed. Retrying parents keep children blocked. A terminal failure/cancellation marks descendants `Cancelled` with `dependency_failed`; independent branches continue. Propagation is bounded per scheduler cycle. Manual retries recheck dependencies; cancelled descendants are not silently resurrected when a parent is retried. Retry selected descendants explicitly after fixing their parents. Workflow jobs/edges are retained independently of ordinary job cleanup so dependencies cannot disappear; define archival/retention for that growing history before a long-running deployment. Workflows do not yet support result-to-input templating, transactional external effects or business checkpoints.

Use `GET /api/workflows` and `/api/workflows/{id}` or the dashboard to inspect runs, steps, results and edges. Sequential package policy remains separate from success dependencies.

## 8. Database cost and validation

One dispatcher per **node**, rather than one per execution slot, polls for available jobs. Its jittered exponential idle delay starts at `Runner__PollMilliseconds` (default 1,000 ms) and caps at `Runner__MaxIdlePollSeconds` (default 30 seconds). Local enqueue/completion/registry signals reduce latency and reset idle backoff. These signals are hints; periodic polling is the durable recovery path for other nodes and future due times. Increasing the maximum saves idle reads while increasing worst-case remote discovery latency. After a cycle that found work, the dispatcher retries quickly, starting at `Runner__BusyPollMilliseconds` (default 50 ms) and doubling up to the normal idle delay, so a burst submitted by another node is picked up without waiting a full poll interval. Jitter is ±10% around each delay. Set `BusyPollMilliseconds` equal to `PollMilliseconds` to disable the fast ramp.

On PostgreSQL and SQL Server, package-free claims, renewals, completions and unkeyed enqueues each run as one fenced batch or CTE round trip (`PlainJobCommands`). The same lease-token, attempt, state and expiry predicates apply, journal and alert rows commit in the same transaction, and enqueue takes the admission lock before counting. Node heartbeats batch the cluster-clock sample, heartbeat update, drain read and package marker into one round trip. No Redis/cache/broker is required.

During execution, a dispatcher shares one ordered search of at most 64 candidate IDs across its free slots. It reads job bodies in groups of at most eight, bounded further by free capacity, and starts each job immediately after that job's lease, attempt and start log commit. It never holds one transaction across the entire window or leases work beyond its free capacity. The window reuses one pooled DB connection while filling slots and releases it before any idle wait; this also avoids repeated connection-reset requests. Every conditional claim rechecks drain, cancellation, queue/manifest placement, channel policy and the candidate's attempt/state/token in SQL. A local heartbeat failure also stops the remaining window. Competing/stale candidate snapshots cannot grant ownership; missed candidates are discovered again by the normal dispatcher. Job bodies remain immutable after submission. This saves repeated candidate/body reads without changing lease recovery or the package lock order.

Attempt completion computes nonnegative duration from its persisted start time in the same conditional SQL update, including attempts recovered after a long outage. Expired takeovers close the exact former lease token rather than scanning every attempt for the job. Attempts and lifecycle logs remain durable and transactional; these optimizations do not disable execution history.

These execution/query optimizations work with the existing version 6 schema; no additional schema upgrade or queue broker is required. They do not change the default idle discovery cap.

A short shared lease elects the scheduler/maintenance node. Due schedule, blocked workflow and expired-lease recovery queries run only there (default every five seconds). One existence-probe request gates those background operations, replacing four separate queries when there is no relevant work; due work still uses the ordinary fenced transactions. A concurrent insert after the probe is picked up on the next scheduler cycle. Node heartbeats read drain state and the package-registry marker together, alongside the normal clock sample and heartbeat update. Retention runs every `Runner__MaintenanceSeconds` (default 300), with indexed expiry scans and at most 1,000 rows per log/attempt/alert/job table per pass. A full batch schedules the next cleanup on the next scheduler cycle until the backlog clears, then returns to the normal maintenance interval. Large backlogs drain gradually rather than triggering one unbounded delete. Package placement refreshes use a small registry marker. Each worker also keeps an immutable digest-addressed ZIP cache: warm executions verify/read the local ZIP instead of downloading the DB blob again, then extract a unique working directory. Corrupt cache entries are refreshed from the DB. Concurrent cold starts may fetch the same archive more than once; publication is atomic. These caches are disposable performance data, not job state. Configure disk quotas and remove stale archives/temp files while workers are stopped; automatic archive eviction is not implemented. Aggregate dashboard reports/stats are coalesced and cached for 15 seconds per API host; visible browser dashboards refresh every 15 seconds, audit loads on demand, and readiness uses one no-scan schema query cached for 15 seconds.

Lease time is sampled from the storage server once per node heartbeat, then advances through a monotonic local timestamp. Samples slower than two seconds are rejected; a failed node heartbeat pauses new claims, and job heartbeat failures cancel execution. This removes local wall-clock jumps from normal lease renewal/expiry. Keep database and host clocks/time zones managed for operational timestamps, business code and calendar correctness. No additional DB clock round trip is required per claim or per job heartbeat. The primary database must still have adequate indexed read/write capacity: durable state, audit, journals and ownership changes have real costs.

`GET /api/diagnostics/database` exposes process-local EF reader/nonquery/scalar command counts without querying the database. These are command counts, not physical IO/transaction round trips. Reader commands can include INSERT/RETURNING. Test scripts write machine-readable evidence under ignored `artifacts/`:

```bash
# Build first. Use disposable databases for provider smoke/fault/load runs.
dotnet restore Runner.sln --locked-mode
dotnet build Runner.sln -c Release --no-restore
python3 scripts/platform_smoke.py
node scripts/oidc_smoke.cjs             # Chromium + Playwright required
python3 scripts/load_smoke.py           # 100 jobs, idle command budget assertion
# Set one of SMOKE_POSTGRES / SMOKE_MSSQL for the following:
python3 scripts/fault_smoke.py          # local TCP DB partition and child/lease recovery

# Separate native backup/restore drill; creates and removes generated databases only.
dotnet restore tools/Runner.Recovery --locked-mode
dotnet build tools/Runner.Recovery -c Release --no-restore
# RECOVERY_PROVIDER=Postgres or Mssql; RECOVERY_CONNECTION supplied securely.
# RECOVERY_CONTAINER names a disposable test container containing native tools/files.
dotnet tools/Runner.Recovery/bin/Release/net11.0/Runner.Recovery.dll
```

The fault drill requires Linux `/proc` to verify child termination and a loopback-accessible real DB; it cuts connections to one node while its peer retains access. The recovery drill uses the local Docker socket and native `pg_dump/pg_restore` or SQL Server BACKUP/CHECKSUM/RESTORE into **different generated databases**. It does not restore over deployment databases. The load drill includes API/audit/test traffic and asserts fewer than 3.5 EF commands/second across two idle nodes with default timings, independently of their eight slots each. These are development-environment checks, not a production soak, physical multi-site partition test, independent security review, or certified RTO/RPO/capacity target. Review [validation evidence](validation.md) for what actually ran.

## 9. Telemetry: Azure Monitor and OTLP

Exporting is off by default. When on, only Runner jobs and what belongs to them leave the process:

| Signal | Exported | Not exported |
|---|---|---|
| Traces | `job.execute` with its child spans (process-mode `job.child`, `host.call`, plugin spans), **only when the job failed or was slow** | Successful fast jobs, HTTP requests, health probes, dashboard polling |
| Metrics | `Meter("Runner")`: `runner.jobs.finished`, `runner.jobs.duration`, `runner.dbqueue.ready`, `runner.dbqueue.deadletter`, `runner.dbqueue.oldest_ready_age` | CPU, memory, GC, runtime, process and ASP.NET Core metrics |
| Logs | Warning and above | Information and below (the console still shows them; job logs stay in the database) |

Span tags are IDs, types, attempts and outcome codes (`runner.job.id`, `runner.job.type`, `runner.job.attempt`, `runner.outcome`, `runner.error_code`). Payloads, message bodies, SQL, script source and secrets are never exported. Child-process spans keep only allow-listed tags; URLs are dropped. A child span keeps its name only for Runner's own spans (`job.child`, `host.call`, even if plugin code renames them); other spans are named after their `ActivitySource`, because a span name can carry SQL, URLs or IDs. A process-mode job sends at most 256 spans, and one of them is always `job.child` with the outcome.

### Azure Monitor setup

1. Create a **workspace-based** Application Insights resource on a Log Analytics workspace.
2. Set the connection string in the environment of every node. It is a secret, so keep it out of committed settings:

   ```bash
   export APPLICATIONINSIGHTS_CONNECTION_STRING='InstrumentationKey=...;IngestionEndpoint=...'
   export Telemetry__AzureMonitor__Enabled=true
   ```

3. Restart the nodes. A missing or malformed connection string logs one startup warning and the node keeps running without the exporter. When Azure Monitor cannot be reached, the exporter retries in memory for a short time and then drops data. It writes no files, and telemetry never blocks or fails a job.

Each node reports `service.name` = `runner` and `service.instance.id` = `Runner:InstanceName` (or the machine name).

### OTLP setup

Set `Telemetry:OtlpEnabled` to `true` and point the exporter at a collector with the standard `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL` and `OTEL_EXPORTER_OTLP_HEADERS` keys. Traces, metrics and logs read them from the host configuration, so they work as environment variables or in `appsettings.json`. For traces, `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`, `_PROTOCOL`, `_HEADERS` and `_TIMEOUT` override the generic keys; a traces endpoint is used as given, while the generic endpoint gets `/v1/traces` appended for `http/protobuf`. Headers often carry an API key: keep them in the environment, not in committed settings. OTLP receives the same filtered signals as Azure Monitor: failed or slow job traces, Runner metrics and Warning+ logs.

### Cost controls

- **Failed or slow traces only.** A successful job keeps its trace only if it ran at least `Telemetry:SlowJobSeconds` (default 30 s). Set a per-type threshold with `Telemetry:SlowJobSecondsByType:<type>`. Each job buffers at most 256 spans, and at most 1000 jobs are buffered at once. Over these caps, spans are dropped.
- **Job telemetry only**, and **Warning+ logs**, as in the table above.
- **Daily cap.** Set a daily cap on the Log Analytics workspace (*Usage and estimated costs → Daily cap*) as a backstop. Data past the cap is lost until the next day.

These controls reduce volume. They do not guarantee that a deployment stays within the Log Analytics free allowance (about 5 GB per month). Volume depends on job counts, failure rates and log volume, so measure it:

```kusto
// Billable volume per table over the last 31 days (Quantity is in MB).
Usage
| where TimeGenerated > ago(31d) and IsBillable
| summarize GB = sum(Quantity) / 1024 by DataType
| order by GB desc
```

### Sample queries

```kusto
// Failed jobs in the last 24 hours (internal spans land in AppDependencies).
AppDependencies
| where TimeGenerated > ago(24h) and Name == "job.execute"
| extend outcome = tostring(Properties["runner.outcome"]), jobType = tostring(Properties["runner.job.type"]), jobId = tostring(Properties["runner.job.id"])
| where outcome != "succeeded"
| project TimeGenerated, jobType, jobId, outcome, DurationMs, OperationId
| order by TimeGenerated desc
```

```kusto
// Slowest job types over 7 days. Only failed or slow traces are exported, so this describes the slow tail, not all jobs.
AppDependencies
| where TimeGenerated > ago(7d) and Name == "job.execute"
| extend jobType = tostring(Properties["runner.job.type"])
| summarize traces = count(), p95Ms = percentile(DurationMs, 95), maxMs = max(DurationMs) by jobType
| order by p95Ms desc
```

```kusto
// Dead-letter growth per queue, hourly.
AppMetrics
| where TimeGenerated > ago(24h) and Name == "runner.dbqueue.deadletter"
| extend queue = tostring(Properties["queue"])
| summarize deadLetters = max(Max) by queue, bin(TimeGenerated, 1h)
| render timechart
```

Alerting on these queries is not set up by Runner. The built-in alert inbox and its webhook are unchanged.

## 10. Why a job is not running

`GET /api/jobs/{id}/why` (Viewer and above) re-reads the job and the state around it and answers in one sentence. The dashboard shows the same sentence in the job details dialog. The answer is a read-only explanation computed at request time; it does not record why a past claim skipped the job.

| Code | Meaning |
| --- | --- |
| `finished` | Succeeded, dead-lettered (with its error code) or cancelled |
| `running` | Running on a node; the lease expiry is shown |
| `lease_expired` | The lease ran out; the next claim recovers it |
| `cancellation_requested` | Cancellation was requested; it will not start again |
| `attempts_exhausted` | Attempts reached the limit |
| `waiting_for_dependency` | A workflow step it depends on has not succeeded (`detail.waitingFor`), or the scheduler promotes or cancels it on its next cycle |
| `not_due` | Scheduled or retrying later |
| `maintenance` | [Maintenance](#maintenance): nothing starts until the shown time |
| `package_disabled` | Packages are disabled, or the package is paused or has no active channel |
| `package_sequential_busy`, `package_concurrency_full` | Package channel limits |
| `no_live_node`, `no_capable_node`, `all_nodes_draining` | Placement blockers (checked only when nodes are registered) |
| `ready` | Eligible now; `detail.ahead` counts eligible jobs ahead (an upper bound, capped at 1000) |

When several things block a job, `code` and `message` name the first and `blockers` lists all of them. Responses never include the payload, error messages or connection details.
