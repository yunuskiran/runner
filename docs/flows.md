# Automation flows

Flows chain steps the way Logic Apps does. For example: fetch a list from an endpoint, loop over it, fetch each item's detail, write rows to a database, then send a mail. A flow is an optional module (`Runner.Flows`) with its own table, schema version (8), job handler (`runner.flow`), payload validator and API.

## Defining a flow in the dashboard

Open **Flows** in the dashboard sidebar. The **Designer** tab builds a flow without writing JSON:

1. Optionally pick a template. *List → foreach → detail → DB → mail* is the full example; *Empty flow* starts blank.
2. Drag steps from the **Actions** palette onto the canvas, or click a palette tile to add it after the selected step. Drop steps into a **For each** box to repeat them per item, or into the **If true** / **Otherwise** branches of a **Condition**. Drag cards to reorder or move them, or use ↑ ↓ ✕ on a card. The designer refuses to move a step inside itself or to nest deeper than four levels.
3. Select a step to edit it in the **Settings** panel. Connections are picked from the ones this server has configured. Query strings and SQL parameters are name/value rows. Under the form, **Insert a value** lists what the step can use (`input`, `run.id`, `item`/`index` inside a loop and outputs of earlier steps); clicking one inserts `{{…}}` into the focused field. Text fields accept JSON, so `404`, `true` or `{"a":1}` keep their type; anything else is text (write `"404"` to force text).
4. Press **Validate**. Validation reports structural errors and any connection names this server does not have configured.
5. Enter a name and version, then press **Register version**. This needs the Admin role; other roles see the designer read-only. Versions are immutable: to change a flow, press **Open in designer** on it, edit, and register the next version.
6. **Select** a version. Then either:
   - press **Run now** with a JSON input, or
   - add a schedule (cron with time zone, or an interval).

   This needs the Operator role. Runs appear under **Job activity**, and each run's log lists the steps it executed.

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
| `fail` | `code` | the job fails with `flow_fail_<code>` |

Templates use `{{ path }}` over these roots:

- `input`
- `run.id`
- `item` and `index` (inside a foreach)
- `actions.<name>` (outputs of earlier actions)

A setting that is exactly one template keeps the value's JSON type. Interpolated values in a `path` are URL-encoded, and in HTML mail bodies they are HTML-encoded. The helpers `length()` and `string()` are available.

Limits per flow:

- At most 200 actions.
- Nesting depth at most 4.
- Definition size at most 256 KiB.
- Action names must be unique across the whole flow.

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

Completed `http`, `database` and `mail` steps are checkpointed per job, for example `each[2].detail`. Each checkpoint is written with lease fencing, so a worker that lost its lease cannot record one. When a run is retried or reclaimed after a crash, completed steps are replayed from their checkpoints and only the remaining steps run.

A crash between an external call and its checkpoint repeats that call, so external side effects are **at least once**. Mail carries an `X-Runner-Idempotency-Key` header (`<run id>:<step path>`) that receivers can use for deduplication. Checkpoints are deleted along with their job by retention.

## Upgrading

`--upgrade-platform` applies version 7 (job checkpoints) and then the module versions (8: flows). It is repeatable. Run it once with a DDL-capable identity before restarting hosts.
