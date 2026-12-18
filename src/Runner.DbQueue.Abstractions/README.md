# Runner.DbQueue.Abstractions

`IDbQueue` for Runner plugins: a Service Bus–style queue stored in the Runner database.

```csharp
public sealed class OrderPlugin : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken ct)
    {
        var queue = context.GetDbQueue();
        await queue.SendAsync("orders", """{"id":42}""", new DbQueueSendOptions(MessageId: "order-42"), ct); // outbox: visible if this attempt succeeds
        foreach (var message in await queue.ReceiveAsync("invoices", maxMessages: 10, ct: ct))
            await queue.CompleteAsync(message, ct); // applied when this attempt succeeds
    }
}
```

- Sends are a transactional outbox: published only when the attempt succeeds; a failed attempt publishes nothing.
- Complete/DeadLetter apply when the consuming attempt succeeds; otherwise the messages return to the queue.
- Delivery is at least once. Deduplicate external side effects with `MessageId`.
- Errors throw `RunnerOperationException` with a stable `Code` (for example `dbqueue_unknown_queue`).
- A job started by a topic subscription reads its message with `context.ReadDelivery()`.

The package ships inside your plugin; `Runner.Contracts` is supplied by the host. Nothing is published to an external feed.
