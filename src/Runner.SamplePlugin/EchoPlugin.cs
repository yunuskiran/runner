using System.Text.Json;
using Runner.Contracts;
using Runner.DbQueue.Abstractions;
using Microsoft.Extensions.Logging;
namespace Runner.SamplePlugin;

/// <summary>Dashboard-installable entry point; the existing EchoHandler remains a legacy configured handler.</summary>
public sealed class EchoPlugin(ILogger<EchoPlugin>? logger = null) : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(context.Payload);
        if (payload.RootElement.TryGetProperty("hostOp", out var operation) && context.InvokeHostAsync is { } invoke)
        {
            // Demonstrates the host-call channel: forward {"hostOp":..,"request":{..}} and report the host's JSON response.
            // Only diagnostic "test." operations are forwarded, so a job payload cannot drive module operations (for example
            // receiving and completing another queue's messages) through this sample; modules have typed clients for that.
            if (operation.GetString() is not { } hostOperation || !hostOperation.StartsWith("test.", StringComparison.Ordinal))
                throw new RunnerOperationException("host_operation_not_allowed");
            context.ReportResult?.Invoke(await invoke(operation.GetString()!, payload.RootElement.GetProperty("request").GetRawText(), cancellationToken));
            return;
        }
        if (payload.RootElement.TryGetProperty("dbqueueSend", out var send))
        {
            // Demonstrates Runner.DbQueue.Abstractions: an outbox send published only if this attempt succeeds.
            var messageId = await context.GetDbQueue().SendAsync(send.GetProperty("queue").GetString()!, send.GetProperty("body").GetString()!, ct: cancellationToken);
            context.ReportResult?.Invoke(JsonSerializer.Serialize(new { messageId }));
            return;
        }
        var name = payload.RootElement.TryGetProperty("name", out var value) ? value.GetString() : "world";
        if (context.WriteLogAsync is { } log) await log("Information", "Dashboard-installed plugin executed", cancellationToken);
        logger?.LogInformation("Echo plugin business log");
        cancellationToken.ThrowIfCancellationRequested();
        context.ReportResult?.Invoke(JsonSerializer.Serialize(new { greeting = $"Hello, {name}!", jobId = context.JobId }));
    }
}
