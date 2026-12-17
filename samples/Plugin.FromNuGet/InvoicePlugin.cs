using System.Text.Json;
using Runner.Contracts;
using Runner.DbQueue.Abstractions;

namespace Example.NuGetPlugin;

[RunnerPlugin(ExecutionMode = PluginExecutionMode.Sequential)]
public sealed class InvoicePlugin : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(context.Payload);
        var delay = payload.RootElement.TryGetProperty("delayMs", out var value) ? value.GetInt32() : 50;
        if (delay is < 0 or > 60000) throw new ArgumentOutOfRangeException(nameof(context));
        if (payload.RootElement.TryGetProperty("receiveQueue", out var source))
        {
            // Peek-lock one message, work on it, then complete: the completion applies only if this attempt succeeds,
            // so a worker that dies mid-way leaves the message to be redelivered to the retry.
            var inbox = context.GetDbQueue();
            var messages = await inbox.ReceiveAsync(source.GetString()!, 1, TimeSpan.FromSeconds(20), cancellationToken);
            await Task.Delay(delay, cancellationToken);
            foreach (var message in messages) await inbox.CompleteAsync(message, cancellationToken);
            context.ReportResult?.Invoke(JsonSerializer.Serialize(new { received = messages.Select(m => new { m.MessageId, m.DeliveryCount }) }));
            return;
        }
        var startedUtc = DateTime.UtcNow;
        await Task.Delay(delay, cancellationToken);
        var finishedUtc = DateTime.UtcNow;
        // Optional outbox notification: published only if this attempt succeeds (requires the dbqueue module).
        if (payload.RootElement.TryGetProperty("notifyQueue", out var queue))
            await context.GetDbQueue().SendAsync(queue.GetString()!, JsonSerializer.Serialize(new { context.JobId, processed = true }),
                new DbQueueSendOptions(MessageId: context.JobId.ToString()), cancellationToken);
        context.ReportResult?.Invoke(JsonSerializer.Serialize(new { context.JobId, context.Attempt, processed = true, startedUtc, finishedUtc }));
    }
}
