# Automation flows

Flows chain steps the way Logic Apps does. For example: fetch a list from an endpoint, loop over it, fetch each item's detail, write rows to a database, then send a mail. A flow is an optional module (`Runner.Flows`) with its own table, schema versions (8, 12), job handler (`runner.flow`), payload validator and API.

## Defining a flow in the dashboard

Open **Flows** in the dashboard sidebar. The **Designer** tab builds a flow without writing JSON:

1. Optionally pick a template. *List → foreach → detail → DB → mail* is the full example; *Empty flow* starts blank.
2. Drag steps from the **Actions** palette onto the canvas, or click a palette tile to add it after the selected step. Drop steps into a **For each** box to repeat them per item, or into a branch of a **Condition**, **Switch**, **Parallel** or **Try / catch**. Drag cards to reorder or move them, or use ↑ ↓ ✕ on a card. The designer refuses to move a step inside itself or to nest deeper than four levels.
3. Select a step to edit it in the **Settings** panel. Connections are picked from the ones this server has configured. Query strings and SQL parameters are name/value rows. Under the form, **Insert a value** lists what the step can use (`input`, `run.id`, `item`/`index` inside a loop and outputs of earlier steps); clicking one inserts `{{…}}` into the focused field. Text fields accept JSON, so `404`, `true` or `{"a":1}` keep their type; anything else is text (write `"404"` to force text).
4. Press **Validate**. Validation reports structural errors and any connection names this server does not have configured.
5. Enter a name and version, then press **Register version**. This needs the Admin role; other roles see the designer read-only. Versions are immutable: to change a flow, press **Open in designer** on it, edit, and register the next version.
6. **Select** a version. Then either:
   - press **Run now** with a JSON input, or
   - add a schedule (cron with time zone, or an interval).

   This needs the Operator role. Runs appear under **Job activity**, and each run's log lists the steps it executed.

![Flow steps in the designer](images/flow-designer-steps.png)

The **JSON** tab shows the definition the designer generates and can edit it directly; switching back to the designer loads the edited JSON. The server validates the definition the same way whichever editor produced it.

The same operations exist under `/api/flows`:

| Endpoint | Purpose |
|---|---|
| `GET /api/flows` | List flows |
| `GET /api/flows/{name}/{version}` | Get one version |
| `GET /api/flows/connections` | List connections |
| `POST /api/flows/validate` | Validate a definition |
| `POST /api/flows` | Register a version |
| `POST /api/flows/{name}/{version}/enabled` | Enable or disable a version |
| `POST /api/flow-runs/{name}/{version}` | Start a run (Operator) |
| `GET /api/flow-runs/{jobId}/waits` | List the waits a run is at |
| `POST /api/flow-runs/{jobId}/signals/{name}` | Send a signal to a waiting run (Operator) |

A run is an ordinary job:

```json
POST /api/jobs
{"type":"runner.flow","payload":{"flow":"orders.sync","version":1,"input":{"status":"open"}}}
```

## Actions

| Type | Settings | Output (`{{actions.<name>...}}`) |
|---|---|---|
| `http` | `connection`, `method`, relative `path`, `query`, `body`, `failOnStatus` (default true) | `status`, `body` |
| `database` | `connection` (Operations connection), static `commandText`, `parameters`, `mode` (`execute`/`query`/`scalar`) | the Operations result |
| `mail` | `connection`, `to`, `cc`, `subject`, `body`, `html` | — |
| `compose` | `value` | the evaluated value |
| `condition` | `if: {left, op, right}`, `actions`, `else` | — |
| `foreach` | `items` (expression yielding an array, at most 10,000 items), `concurrency` 1–20, `actions` | `count` |
| `switch` | `on` (expression), `cases: [{value, actions}]` (1–20), `default` | `case` (index or `default`) |
| `parallel` | `branches: [{name, actions}]` (2–10) | `branches` |
| `scope` | `actions`, `catch`, `finally` | `status`, `error.code`, `error.action` |
| `variable` | `op` (`init`/`set`/`increment`/`append`), `variable`, `value` | `value` |
| `delay` | `seconds` or `until` | `resumedAt` |
| `wait` | `signal`, `timeoutSeconds`, `onTimeout` (`fail`/`continue`) | `signal`, `payload`, `by`, or `timedOut` |
| `flow` | `flow`, `version`, `input` | the child run's result |
| `fail` | `code` | the job fails with `flow_fail_<code>` |
| `dbqueue` | `operation` (`send`/`receive`/`deadletter`) and a literal `queue`; see [DbQueue](#dbqueue) | `send`: `messageId`; `receive`: `messages`, `sessionId`; `deadletter`: `deadLettered` |

Templates use `{{ path }}` over these roots:

- `input`
- `run.id`
- `item` and `index` (inside a foreach)
- `actions.<name>` (outputs of earlier actions)
- `variables.<name>`

A setting that is exactly one template keeps the value's JSON type. Interpolated values in a `path` are URL-encoded, and in HTML mail bodies they are HTML-encoded. The helpers `length()` and `string()` are available.

Limits per flow:

- At most 200 actions.
- Nesting depth at most 4.
- Definition size at most 256 KiB.
- Action names must be unique across the whole flow.

## Waiting steps

`delay`, `wait`, `flow` and long retries **suspend** the job. It returns to Pending with its checkpoints, holds no worker, uses up no attempt, and any node resumes it. A restart or a lost node does not lose the wait. The run's log shows `Suspended until … at "<step>"`.

- Waiting steps need checkpoints, so `"checkpoints": false` is rejected.
- They cannot be combined with a DbQueue `receive` in the same flow, because message locks do not survive a suspend.
- Inside `parallel` and a `foreach` with concurrency above 1, every item or branch runs until it finishes or waits; the job then sleeps until the earliest resume time. A `foreach` that runs one item at a time finishes an item, its waits included, before it starts the next.

**Delay.** `{"type":"delay","seconds":60}` or `{"type":"delay","until":"{{input.startAt}}"}`, at most 31 days.

**Wait for approval.**

```json
{"name":"approval","type":"wait","signal":"approve","timeoutSeconds":86400,"onTimeout":"fail"}
```

Open the waiting run under **Job activity** and press **Approve** or **Reject** (Operator role), or call `POST /api/flow-runs/{jobId}/signals/{name}` with any JSON body up to 16 KiB. The first signal for a name wins; a second one gets 409. A signal may arrive before the run reaches the wait. Both buttons continue the run with `payload.decision` set to `approve` or `reject`, so branch on it:

```json
{"name":"ok","type":"condition","if":{"left":"{{actions.approval.payload.decision}}","op":"equals","right":"approve"},"else":[{"name":"stop","type":"fail","code":"rejected"}]}
```

![Approving a waiting run](images/flow-approval.png)

The output's `by` is the signed-in user or key that sent the signal. Without a signal in time the step fails with `flow_wait_timeout`, or continues with `timedOut: true`. Signal names are unique in a flow and stored once per run, so one signal answers a wait inside `foreach` for every item. A signal for a wait that already timed out or was abandoned gets 409.

**Child flow.** `{"type":"flow","flow":"billing.close","version":3,"input":{"id":"{{item.id}}"}}` runs a pinned version as its own job. The version must exist and be enabled when the parent is registered. The parent is woken when the child ends; it also looks every 5 minutes, which covers a cancelled child. A child that fails or is cancelled fails the step with `flow_child_failed`. Children nest at most 5 levels. Cancelling a parent, or the failure of another `parallel` branch, does not cancel its child.

## Branches, errors and variables

- **Switch** runs the first case whose `value` equals `on`, otherwise `default`.
- **Parallel** runs all branches at once. The first failure stops the others and fails the step.
- **Try / catch** (`scope`): when a step in `actions` fails, `catch` runs and the flow continues; it reads `{{actions.<scope>.error.code}}` and `.error.action`. Without a `catch` the error stops the run. `finally` runs in both cases. Cancellation and a lost lease are never caught.
  - **A caught error is final for that run.** Later attempts and the dashboard's **Retry** go on from the `catch`; they do not run the failed step again, because the `catch` may already have undone earlier steps. To repeat a failing call, give the step a retry policy; to start over, start a new run. A timed-out `wait` also keeps its deadline.
- **Variables** are created with `init` at the top level and read as `{{variables.<name>}}`. A flow holds at most 50 variables and 64 KiB. They cannot change inside `parallel` or a `foreach` with concurrency above 1.

## Retrying one step

`http`, `database`, `mail` and DbQueue `send` accept a retry policy (**Try again when this step fails** in the designer):

```json
"retry": {"count": 5, "interval": 30, "type": "exponential", "maxInterval": 600}
```

`count` is 1–10 and `interval` is in seconds. `exponential` doubles the wait each time, with ±10% jitter. Waits up to 30 seconds stay in the worker; longer ones suspend the job. After the last retry the step fails as usual; if the whole job is attempted again, the step gets one more call, not a new series. A retried call may have reached the other system, so it stays **at least once**.

## Triggers

| Trigger | How |
|---|---|
| Dashboard | **Run now** or a schedule |
| API | `POST /api/flow-runs/{name}/{version}` with the input as JSON body (Operator), optional `Idempotency-Key` header (prefixes `schedule:`, `dbqueue:`, `hook:` and `child:` are reserved) |
| DbQueue | A topic subscription that targets a flow, see [dbqueue.md](dbqueue.md) |
| Webhook | `POST /hooks/flows/{trigger}` with a signature |

A webhook trigger is configured on the server. The secret stays in configuration or an environment variable, and the trigger only names it:

```json
"Flows": { "Triggers": { "orders": { "Flow": "orders.sync", "Version": 1, "SecretEnv": "ORDERS_HOOK_SECRET" } } }
```

The sender signs every request: `X-Runner-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256(secret, t + "." + body)>`. Answers: 202 with the run `id`, 401 for a wrong signature or one more than 5 minutes off, 404 for an unknown trigger, 413 above 256 KiB, 503 when the secret is not set. The same signed request starts one run even if it is delivered twice.

## DbQueue

The `dbqueue` action uses Runner's own queue (the optional `dbqueue` module, see [dbqueue.md](dbqueue.md)). The designer's **DbQueue** card switches its fields with the operation and lists queues from `GET /api/queues`. If the module is disabled, the flow is rejected with `DbQueue module is not enabled`.

- `send`: `body` (template; a non-string value is sent as JSON), optional `messageId`, `correlationId`, `sessionId`, `properties` (string values) and `delaySeconds` (0–2678400). It is an outbox send: the message is published only when the flow job succeeds.
- `receive`: optional `maxMessages` (1–100, default 1), `maxWaitSeconds` (0–20) and `sessionId`. On a session queue an empty `sessionId` takes the next free session, waiting up to `maxWaitSeconds` for one to become free. Loop over `{{actions.<name>.messages}}` with `foreach`. Each message has `messageId`, `lockToken`, `sequenceNumber`, `body`, `correlationId`, `sessionId`, `properties`, `deliveryCount`, `enqueuedUtc`, `lockedUntilUtc` and `lockSeconds` (the queue's lock duration). Received messages are completed when the run succeeds. While the run lasts, their locks (and the session lock) are renewed every half of the queue's lock duration (60 s by default); a lock reported lost is no longer renewed, and that message may be delivered again (at least once).
- `deadletter`: `lockToken` (for example `{{item.lockToken}}`) and an optional `reason` (at most 256 characters).

Settlement follows the run. When every step succeeds, received messages that were not dead-lettered are completed in the same transaction that completes the job. If the run fails, they return to the queue and are delivered again with a higher `deliveryCount`. Receive steps are not checkpointed: a retried run receives again, possibly different messages. For that reason, once a `receive` has run, the steps after it (including those in its `foreach`) are neither replayed from nor recorded as checkpoints. Processing is at least once, so deduplicate external side effects with `messageId`.

```json
{"actions":[
  {"name":"r","type":"dbqueue","operation":"receive","queue":"orders","maxMessages":20},
  {"name":"each","type":"foreach","items":"{{actions.r.messages}}","actions":[
    {"name":"post","type":"http","connection":"shop","method":"POST","path":"/orders","body":"{{item.body}}","failOnStatus":false},
    {"name":"bad","type":"condition","if":{"left":"{{actions.post.status}}","op":"equals","right":422},
     "actions":[{"name":"dl","type":"dbqueue","operation":"deadletter","queue":"orders","lockToken":"{{item.lockToken}}","reason":"rejected by shop"}]}
  ]}
]}
```

## Connections and safety

Connections are named in configuration. Secrets never appear in flow definitions, payloads or API responses.

```json
"Flows": {
  "Http": { "shop": { "BaseUrl": "https://shop.example/api/", "Headers": { "Authorization": "<from secret store>" }, "TimeoutSeconds": 30, "MaxResponseBytes": 4194304 } },
  "Smtp": { "smtp": { "Host": "smtp.example", "Port": 587, "EnableSsl": true, "From": "runner@example.com", "UserName": "...", "Password": "<from secret store>" } }
}
```

Database actions use the existing `Operations:Connections` entries.

An SMTP connection with a `UserName` must keep `EnableSsl` true; otherwise the server refuses to send the credentials (`flow_smtp_credentials_require_tls`) and the dashboard lists the connection as having incomplete settings.

- **HTTP:** HTTP paths are resolved strictly under the connection base address. A different scheme, host or port, or a path that escapes the base, is rejected, and redirects are not followed.
- **Database:** SQL text is static: `{{` is rejected in `commandText`, so values must go through `parameters`.
- **Audit:** The audit log records the flow name, version and definition hash, never the definition.

Flows run with host privileges, like any other built-in operation; they are not a sandbox.

## Retries and checkpoints

Completed `http`, `database`, `mail`, `wait` and `flow` steps are checkpointed per job, for example `each[2].detail`. Each checkpoint is written with lease fencing, so a worker that lost its lease cannot record one. When a run is retried or reclaimed after a crash, completed steps are replayed from their checkpoints and only the remaining steps run.

A crash between an external call and its checkpoint repeats that call, so external side effects are **at least once**. Mail carries an `X-Runner-Idempotency-Key` header (`<run id>:<step path>`) that receivers can use for deduplication. Checkpoints are deleted along with their job by retention.

## Upgrading

`--upgrade-platform` applies version 7 (job checkpoints) and then the module versions (8: flows, 12: flow signals). It is repeatable. Run it once with a DDL-capable identity before restarting hosts.
