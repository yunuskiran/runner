using System.Text.Json;
using Runner.Contracts;

namespace Samples.CustomerImport;

/// <summary>Imports rows and reports how many, so that "Warn about unusual runs" can compare the number between runs.</summary>
public sealed class CustomerImportPlugin : IRunnerPlugin
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(context.Payload);
        var rows = payload.RootElement.TryGetProperty("rows", out var value) ? value.GetInt32() : 1000;

        for (var done = 0; done < rows; done += 500)
            await Task.Delay(20, cancellationToken); // Replace with your work. It may run again after a failure, so make it repeatable.

        if (context.InvokeHostAsync is { } host)
            await host("run.measure", JsonSerializer.Serialize(new { measures = new Dictionary<string, double> { ["rows imported"] = rows } }), cancellationToken);
        context.ReportResult?.Invoke(JsonSerializer.Serialize(new { rows }));
    }
}
