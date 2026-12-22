# DbQueue

DbQueue is a Service Bus–style queue stored in the Runner database. It is for messaging **inside Runner**: between plugins, between flows, and between plugins and flows. It is an optional module (`Runner.DbQueue`, schema version 11). It is enabled by default and can be turned off with `Modules__dbqueue__Enabled=false`.

Messages are written through a **transactional outbox**. A job's sends are staged under its lease and are published in the same database transaction that records the job's success. If the job fails, is cancelled or loses its lease, nothing it sent is published.

## Concepts

| DbQueue | Azure Service Bus equivalent | Notes |
|---|---|---|
| Queue | Queue | Pulled by plugins and flows with peek-lock receive. |
| Topic + subscription | Topic + subscription | Every message is copied to each subscription, and each copy runs as **one job**: a job type, a plugin package (its active version) or a pinned flow version. |
| `SendAsync` | `ServiceBusSender.SendMessageAsync` | Outbox: published when the sending job succeeds. |
| `ReceiveAsync` (peek-lock) | `ServiceBusReceiver.ReceiveMessagesAsync` | `maxMessages` 1–100, `maxWait` ≤ 20 s. |
| `CompleteAsync` / `DeadLetterAsync` | `CompleteMessageAsync` / `DeadLetterMessageAsync` | Applied when the receiving job **succeeds**; otherwise the message returns to the queue. |
| `AbandonAsync` | `AbandonMessageAsync` | Returns the message now; the delivery count stays incremented. |
| `RenewLockAsync` | `RenewMessageLockAsync` | |
| Sessions (`RequiresSession`) | Sessions | FIFO per `SessionId`, one lock holder per session, and session state (≤ 64 KiB) that is saved when the job succeeds. |
| `MessageId` + duplicate window | Duplicate detection | A repeated `MessageId` inside the queue's window is dropped. |
| `Delay`, `TimeToLive` | `ScheduledEnqueueTime`, `TimeToLive` | Expired messages are dead-lettered with reason `expired`. |
| `MaxDeliveryCount` | `MaxDeliveryCount` | When exceeded, the message is dead-lettered with reason `max_delivery_exceeded`. |
| Dead letters | Dead-letter sub-queue | Shown on the **Queues** screen; an Operator can requeue or delete them. |

AMQP and external clients are out of scope: only code running in Runner (plugins and flows) uses DbQueue.

## Guarantees

- **Exactly once inside the Runner database.** Publishing a job's sends, applying its Complete/DeadLetter settlements, saving session state and completing the job itself commit in **one transaction**, fenced by the job's lease token. One successful attempt therefore produces each of these effects exactly once.
- **At least once for everything else.** A job can run more than once (a crash, a lost lease or a retry), and a message can be delivered more than once (its lock expires, or its consumer fails). External side effects, such as HTTP calls, emails and writes to other databases, are therefore **at least once**. Use `MessageId` to deduplicate them. DbQueue makes no exactly-once promise for anything outside the Runner database.
- **Topic delivery** creates exactly one job per message and subscription. The job's idempotency key is `dbqueue:{subscription}:{copy}`, and copies are claimed with `FOR UPDATE SKIP LOCKED` on PostgreSQL and `UPDLOCK, READPAST` on SQL Server. Two nodes relaying the same topic cannot create two jobs; `scripts/cluster_smoke.py` checks this on both providers.
- **Session order.** On a session queue, a session's messages are received in send order, by one lock holder at a time. A session topic keeps one job in flight per subscription and session. Taking over an expired session lock returns the previous holder's locked messages to the session first, so the new holder continues in send order. A busy session or a held subscription (for example a package with no active version) does not delay other subscriptions.

## Plugins

Add the `Runner.DbQueue.Abstractions` package. `scripts/pack-plugin-sdk.sh` builds it into `artifacts/nuget`; nothing is published to an external feed. The package ships inside your plugin; `Runner.Contracts` is supplied by the host. Calls go through the attempt's lease-fenced host channel, in-process or over the process-isolation IPC.

```csharp
using Runner.Contracts;
using Runner.DbQueue.Abstractions;

public sealed class OrderPlugin : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var queue = context.GetDbQueue();

        // Outbox send: visible only if this attempt succeeds.
        await queue.SendAsync("invoices", """{"order":42}""", new DbQueueSendOptions(MessageId: "invoice-42"), ct);

        // Peek-lock receive; settlement applies when this attempt succeeds.
        foreach (var message in await queue.ReceiveAsync("orders", maxMessages: 10, maxWait: TimeSpan.FromSeconds(5), ct))
        {
            if (message.Body.Contains("\"invalid\"")) await queue.DeadLetterAsync(message, "invalid order", ct);
            else await queue.CompleteAsync(message, ct);
        }

        // Sessions: FIFO per session, with state saved on success.
        if (await queue.AcceptSessionAsync("customer-events", ct: ct) is { } session)
        {
            var state = await session.GetStateAsync(ct);
            foreach (var message in await session.ReceiveAsync(20, ct: ct)) await queue.CompleteAsync(message, ct);
            await session.SetStateAsync("""{"seen":true}""", ct);
        }
    }
}
```

A job started by a topic subscription reads its message with `context.ReadDelivery()`. Its fields are `Queue`, `Subscription`, `MessageId`, `CorrelationId`, `SessionId`, `SequenceNumber`, `Properties`, `Body` and `EnqueuedUtc`.

Errors throw `RunnerOperationException` with a stable `Code`. If one escapes, the attempt fails with that code. A code is stored only when it is an identifier (`^[a-z0-9_.-]{1,64}$`); any other code, which could carry a message or a secret, is stored as `handler_failed`. This applies to every plugin's `RunnerOperationException`, in-process and in process mode.

The bundled sample plugin (`sample.echo`) forwards only host operations whose name starts with `test.`, and fails with `host_operation_not_allowed` for others, so a job payload cannot use it to reach DbQueue.

## Flows

The `dbqueue` action supports the `send`, `receive` and `deadletter` operations; see [flows.md](flows.md#dbqueue). Received messages are completed when the flow run succeeds and returned to the queue when it fails. A `deadletter` step inside a `foreach` (`{{item.lockToken}}`) dead-letters selected messages instead. While a flow run lasts, it renews its message locks (and its session lock) every half of the queue's lock duration. The receive and accept-session responses carry that duration (`lockSeconds`), so renewal does not depend on the worker's clock agreeing with the database's. A session receive that returns no messages still keeps its session locked for the whole run. Renewal stops at the end of the run or when a lock is reported lost (`dbqueue_lock_lost`, logged as a warning on the job); another consumer can then receive that message (at least once). A session `receive` without a `sessionId` waits up to `maxWaitSeconds` for a session to become free, polling at most every 500 ms, and returns no messages when none frees up in time. The designer's **DbQueue** card lists queues from `GET /api/queues`.

## Topics and subscriptions

A topic subscription targets one of the following:

- a **job type** (for example a handler);
- a **plugin package**: the job runs the package's active version, pinned when the job is created. Copies wait while the package has no active version, its channel is disabled, or package support is off on the node (`Packages:Enabled=false`);
- a **flow version**: the job type is `runner.flow` and the payload is `{flow, version, input}`, where `input` is the delivery.

Each copy becomes a job with the subscription's `MaxAttempts` (default 5). Deleting a subscription removes its undelivered copies; jobs that already started keep running. A copy whose target rejects the payload is dead-lettered as `target_rejected: …`. A delivery job that runs out of attempts appears in the topic's dead letters as a `job`; **Retry job** retries it.

## Administration and roles

| Route | Role |
|---|---|
| `GET /api/queues`, `GET /api/queues/{name}/stats`, `GET /api/queues/{name}/subscriptions`, `GET /api/queues/{name}/deadletters` | Viewer (dead-letter body previews, 512 characters, for Operator and Admin only) |
| `POST /api/queues`, `PUT /api/queues/{name}`, `DELETE /api/queues/{name}`, `POST/DELETE /api/queues/{name}/subscriptions[/{subscription}]` | Admin |
| `POST /api/queue-ops/{name}/messages` (test send, published at once), `POST /api/queue-ops/{name}/deadletters/{id}/requeue`, `DELETE /api/queue-ops/{name}/deadletters/{id}`, `POST /api/queue-ops/{name}/deadletters/requeue-all`, `DELETE /api/queue-ops/{name}/deadletters` | Operator |

`PUT /api/queues/{name}` is a partial update: it changes only the fields in the body (`enabled`, `lockSeconds`, `maxDeliveryCount`, `defaultTtlSeconds`, `duplicateWindowSeconds`) and keeps the others. `defaultTtlSeconds: 0` removes the default time to live. The dashboard's **Settings** editor sends only the fields you changed.

`DELETE /api/queues/{name}` removes the queue or topic with all its messages (ready, scheduled, locked and dead-lettered), subscriptions with their undelivered copies, session rows and duplicate records, in one transaction. It cannot be undone. Delivery jobs that a topic already created keep running. A job that later sends to, or settles a message of, the deleted queue fails with `dbqueue_unknown_queue` or `dbqueue_lock_lost`. The dashboard asks for confirmation first.

Queue health is published as OpenTelemetry gauges on the `Runner` meter, tagged with `queue`: `runner.dbqueue.ready`, `runner.dbqueue.deadletter` and `runner.dbqueue.oldest_ready_age` (seconds). One grouped read refreshes them at most every 60 s, for the first 200 queues by name.

Audit intent is persisted before every write, as for the rest of the API. Audit details name the queue, message ID and sizes, never the body. Requeue resets the delivery count; for a topic delivery job it retries the job through the same admission check as `/api/jobs/{id}/retry`.

**Requeue all** and **Delete all** handle at most 1000 dead letters per call, oldest first, and return `{processed, remaining}`; call again until `remaining` is 0. Requeue all returns messages first, then retries dead-lettered delivery jobs one at a time. It tries a session that has another delivery in flight once per call and skips that session's other jobs without opening a transaction. Skipped jobs stay in `remaining`, so `remaining` can stay above 0 while a session is busy; call again after its delivery finishes. It stops early when the job queue is full. Delete all removes dead-lettered messages only; delivery jobs leave through job retention. The audit entry records the queue, the action and the count.

## Limits and defaults

| Setting | Value |
|---|---|
| Queue, topic and subscription names | `^[a-zA-Z][a-zA-Z0-9_.-]{0,119}$` |
| Body | ≤ 256 KiB (UTF-8) |
| Properties | string → string, ≤ 16 KiB as JSON |
| `MessageId`, `CorrelationId`, `SessionId` | ≤ 128 characters |
| Receive | 1–100 messages, wait ≤ 20 s |
| Session state | ≤ 64 KiB |
| Lock | 60 s (5–3600) |
| Max deliveries | 10 (1–1000) |
| Duplicate window | 600 s (0–604800) |
| Default time to live | none (1 s – 366 days) |
| Delay | 0 – 31 days |
| Dead-letter reason | ≤ 256 characters |
| Host call payload | ≤ 1 MiB per request or response |
| Host calls per attempt in process mode | 2000 (beyond that the attempt fails with `host_call_limit`) |

## Error codes

| Code | Meaning |
|---|---|
| `dbqueue_unknown_queue` | No queue or topic with that name. |
| `dbqueue_queue_disabled` | The queue is disabled. |
| `dbqueue_wrong_kind` | For example, receiving from a topic. |
| `dbqueue_session_required` / `dbqueue_session_not_enabled` | Session ID missing on a session queue, or given for a queue without sessions. |
| `dbqueue_body_too_large` / `dbqueue_properties_too_large` / `dbqueue_state_too_large` | A limit above was exceeded. |
| `dbqueue_invalid_request` | Malformed request (IDs, delay, TTL, batch size). |
| `dbqueue_lock_lost` / `dbqueue_session_lock_lost` | The lock or session lock belongs to another attempt, or was released. |
| `dbqueue_unavailable` | A flow ran without the host call channel. |
| `host_operation_unknown` | The dbqueue module is not enabled on this host. |

## Operations and database load

- A background relay on every node fans out topic messages and creates delivery jobs in batches of up to 100 rows. When idle it backs off from 1 s to 30 s and wakes early when a send, requeue or completion happens on that node.
- Maintenance runs every 15 s on each node, in bounded batches. It deletes staged sends of attempts that lost their lease (30 s after the lease expired, as a grace for clock skew between nodes), forgets the node's record of attempts that ended without completing, releases locks whose owner is gone or expired, dead-letters expired messages, and removes expired duplicate records and idle session rows.
- Multi-instance deployments use PostgreSQL or SQL Server. SQLite is single-node.

## Upgrading

`--upgrade-platform` applies module version 11 (dbqueue) after the core versions and module versions 8–10. It is repeatable. The provider-specific SQL is under `src/Runner.DbQueue/Migrations/`. New databases are created with `EnsureCreated`.
