using System.Text.Json;
using Runner.Contracts;
namespace Runner.SamplePlugin;

/// <summary>Test entry point: forwards {"op":..,"request":{..}} to the host and reports the host's JSON response.</summary>
public sealed class HostCallPlugin : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(context.Payload);
        var invoke = context.InvokeHostAsync ?? throw new InvalidOperationException("Host calls are unavailable");
        var response = await invoke(payload.RootElement.GetProperty("op").GetString()!, payload.RootElement.GetProperty("request").GetRawText(), cancellationToken);
        context.ReportResult?.Invoke(response);
    }
}
