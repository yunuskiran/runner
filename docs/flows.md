# Automation flows

Flows chain steps the way Logic Apps does. For example: fetch a list from an endpoint, loop over it, fetch each item's detail, write rows to a database, then send a mail. A flow is an optional module (`Runner.Flows`) with its own tables, schema versions (8 and 12), job handler (`runner.flow`), payload validator and API.

## Defining a flow in the dashboard

Open **Flows** in the dashboard sidebar. The **Designer** tab builds a flow without writing JSON:

1. Optionally pick a template. *List → foreach → detail → DB → mail* is the full example; *Empty flow* starts blank.
2. Drag steps from the **Actions** palette onto the canvas, or click a palette tile to add it after the selected step. Drop steps into a **For each** box to repeat them per item, or into the branches of a **Condition**, **Switch**, **Scope** or **Parallel** box. Drag cards to reorder or move them, or use ↑ ↓ ✕ on a card. The designer refuses to move a step inside itself or to nest deeper than four levels.
3. Select a step to edit it in the **Settings** panel. Connections are picked from the ones this server has configured. Query strings and SQL parameters are name/value rows. Under the form, **Insert a value** lists what the step can use (`input`, `run.id`, `item`/`index` inside a loop and outputs of earlier steps); clicking one inserts `{{…}}` into the focused field. Text fields accept JSON, so `404`, `true` or `{"a":1}` keep their type; anything else is text (write `"404"` to force text).
4. Press **Validate**. Validation reports structural errors and any connection names this server does not have configured.
5. Enter a name and version, then press **Register version**. This needs the Admin role; other roles see the designer read-only. Versions are immutable: to change a flow, press **Open in designer** on it, edit, and register the next version.
6. **Select** a version. Then either:
   - press **Run now** with a JSON input, or
   - add a schedule (cron with time zone, or an interval).

   This needs the Operator role. Runs appear under **Job activity**, and each run's log lists the steps it executed.

![Designer with a scope, parallel branches, a child flow, an approval and a switch](images/flow-durable-steps.png)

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

A run is an ordinary job. `POST /api/flow-runs/{name}/{version}` starts one with the body as input (Operator role, optional `Idempotency-Key` header, body at most 64 KiB), and `POST /api/jobs` works too:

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
| `fail` | `code` | the job fails with `flow_fail_<code>` |
| `delay` | `seconds` (1–2678400) or `until` (ISO 8601 time or template; UTC without an offset, at most 31 days ahead) | `resumedAt` |
| `scope` | `actions` plus `catch`, `finally` or both | `status` (`Succeeded`/`Failed`), `error` |
| `switch` | `on`, `cases: [{value, actions}]` (at most 20), `default` | `matched`, `default` |
| `parallel` | `branches: [{actions}]` (2–10) | `branches` |
| `variable` | `op` (`init`/`set`/`increment`/`append`), `variable`, `value` | the new value |
| `wait` | `signal` or `signals` (1–10 names), `timeoutSeconds` (default 604800), `onTimeout` (`fail`/`continue`) | `signal`, `payload`, `by`, `timedOut` |
| `flow` | `flow`, `version`, `input`, `maxAttempts` (1–20, default 3) | the child's result with its `output` and `jobId` |
| `dbqueue` | `operation` (`send`/`receive`/`deadletter`) and a literal `queue`; see [DbQueue](#dbqueue) | `send`: `messageId`; `receive`: `messages`, `sessionId`; `deadletter`: `deadLettered` |

Templates use `{{ path }}` over these roots:

- `input`
- `run.id`
- `item` and `index` (inside a foreach)
- `actions.<name>` (outputs of earlier actions)
- `variables.<name>`
- `error.code` and `error.action` (inside `catch`)

A definition may have an `output` next to `actions`: a template evaluated after the last step and stored in the job result (at most 64 KiB).

A setting that is exactly one template keeps the value's JSON type. Interpolated values in a `path` are URL-encoded, and in HTML mail bodies they are HTML-encoded. The helpers `length()` and `string()` are available.

Limits per flow:

- At most 200 actions.
- Nesting depth at most 4.
- Definition size at most 256 KiB.
- Action names must be unique across the whole flow.

## Steps that wait

`delay`, `wait`, `flow` and long retry pauses **suspend** the job: the run saves where it is, releases its worker and continues later on any node. A suspend does not use an attempt. When the run continues, it starts from the top, completed steps are replayed from their checkpoints, and variables, conditions and `compose` are computed again from the same values. Steps that suspend therefore need checkpoints (`"checkpoints": false` is rejected) and cannot be combined with a DbQueue `receive`, whose locks end with the attempt; use a topic subscription that starts one flow per message instead.

### Retry one step

`http`, `database`, `mail` and DbQueue `send` accept a retry policy:

```json
"retry": {"count": 5, "interval": 10, "type": "exponential", "maxInterval": 600}
```

`count` (1–10, default 3) is the number of retries after the first call, `interval` (default 10) and `maxInterval` (default 3600) are 1–86400 seconds, and `type` is `fixed` (default) or `exponential`. Each pause varies by ±10%. If the longest pause is over 30 seconds the job suspends between tries; otherwise it waits in place. Expression errors are not retried. When all retries fail, the step fails, and a later attempt of the job starts its retries again.

### Handle errors with a scope

When a step in `actions` fails, `catch` runs with `error.code` and `error.action`, and the flow goes on after the scope. `finally` runs in both cases. Without `catch`, or when `catch` itself fails, the scope fails after `finally`. Cancellation, a lost lease and a suspend are not errors and are never caught.

A caught failure is recorded. If the run suspends or is retried after that, the steps in `actions` are not run again: finished ones are replayed and the failed one stays failed.

### Parallel branches

Branches run at the same time in one worker slot. The first failure stops the others and fails the step. If branches wait, the run resumes at the earliest time; `foreach` with `concurrency` above 1 behaves the same way. Variables cannot be written inside `parallel` or such a `foreach`, because their order would not be repeatable.

### Variables

`init` creates a variable, `set` replaces it, `increment` adds `value` (default 1) to a number, and `append` adds to an array or a text. A run holds at most 50 variables and 64 KiB.

### Approvals and other signals

```json
{"name":"approval","type":"wait","signals":["approve","reject"],"timeoutSeconds":86400,"onTimeout":"continue"}
```

An Operator sends a signal from the run's details under **Job activity**, or with the API:

```json
POST /api/flow-runs/{jobId}/signals/approve
{"note":"checked with finance"}
```

![Approving a waiting flow run](images/flow-approval.png)

The payload is an optional JSON object of at most 16 KiB. Signal names are unique in a flow, a name can be sent once per run (`409` afterwards, and also when the run no longer waits for it, for example after a time limit that a `catch` handled), and the first signal to arrive wins. A signal sent before the run reaches its `wait` is kept. `GET /api/flow-runs/{jobId}/waits` lists what a run is waiting for. The time limit is fixed when the step is first reached; after it the step fails with `flow_wait_timeout` or, with `"onTimeout": "continue"`, returns `timedOut: true`. `wait` cannot be used inside `foreach`; start a child flow per item.

A signal does not check who may approve: every Operator can send every signal. `by` holds the sender's identity, so a flow can test it.

### Child flows

`flow` starts another registered flow version as its own job, in the parent's queue and with its priority, and waits for it without holding a worker. The child version must exist when the parent is registered. The step returns the child's result; if the child ends in the dead letter state or is cancelled, the step fails with `flow_child_failed`. Children can be nested five levels deep. Cancelling a parent does not cancel a child that is already queued. A parent stays tied to its child job: after a child failure, retry the child first and then the parent.

## Start a flow with a webhook

```json
"Flows": { "Triggers": { "orders": { "Flow": "orders.sync", "Version": 1, "SecretEnv": "ORDERS_WEBHOOK_SECRET" } } }
```

`SecretEnv` names an environment variable that holds the secret (at least 32 characters). The caller sends the flow input as a JSON object of at most 256 KiB:

```
POST /hooks/flows/orders
X-Runner-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256 of "<t>.<raw body>">
```

| Status | Meaning |
|---|---|
| 202 | The run is queued; the body holds its `id`. Repeating the same signed request returns the same run while that job is retained. |
| 400 | The body is not a JSON object. |
| 401 | The signature is wrong or more than five minutes old. |
| 404 | No such trigger. |
| 413 | The body is too large. |
| 429 | More than about 60 requests a minute from one address. |
| 503 | The secret is not configured, the flow is disabled, or the job limit is reached. Try again later. |

A sender that signs a retry again with a new time starts a new run. Put a unique value in the input and make the flow tolerate repeats if that matters. Behind a reverse proxy, set `Security:TrustedProxy`; otherwise the rate limit counts the proxy's address. Accepted deliveries are written to the audit log as `webhook:<trigger>`, without the body.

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

`--upgrade-platform` applies version 7 (job checkpoints) and then the module versions (8 and 12: flows; 12 adds the signals table). It is repeatable. Run it once with a DDL-capable identity before restarting hosts.
