using System.Text;
using Runner.Contracts;
namespace Runner.Engine;

/// <summary>The running attempt a host operation acts for. Operations fence their writes with <see cref="Job.LeaseToken"/>.</summary>
public sealed record HostCall(Job Job);

/// <summary>A named operation that plugins and flows reach through <see cref="JobContext.InvokeHostAsync"/>.</summary>
public interface IHostOperation
{
    string Name { get; }
    Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct);
}

/// <summary>Resolves host operations registered by modules. Request and response sizes are bounded.</summary>
public sealed class HostOperationRegistry(IEnumerable<IHostOperation> operations)
{
    public const int MaxPayloadBytes = 1024 * 1024;
    private readonly Dictionary<string, IHostOperation> byName = operations.ToDictionary(x => x.Name, StringComparer.Ordinal);

    public bool Has(string name) => byName.ContainsKey(name);

    public async Task<string> InvokeAsync(HostCall call, string operation, string requestJson, CancellationToken ct)
    {
        if (!byName.TryGetValue(operation, out var handler)) throw new JobExecutionException("host_operation_unknown");
        if (Encoding.UTF8.GetByteCount(requestJson) > MaxPayloadBytes) throw new JobExecutionException("host_payload_limit");
        var response = await handler.InvokeAsync(call, requestJson, ct);
        if (Encoding.UTF8.GetByteCount(response) > MaxPayloadBytes) throw new JobExecutionException("host_payload_limit");
        return response;
    }
}

/// <summary>Builds the execution context of one claimed attempt with its lease-fenced host services.</summary>
public static class JobContexts
{
    public static JobContext Create(Job job, JobStore store, HostOperationRegistry? host, Action<string> reportResult, RunMeasures? measures = null) =>
        new(job.Id, job.Payload, job.Attempts)
        {
            WriteLogAsync = (level, message, ct) => { measures?.Log(job, level, message); return store.WriteLogAsync(job, level, message, ct); },
            LoadCheckpointsAsync = ct => store.LoadCheckpointsAsync(job.Id, ct),
            SaveCheckpointAsync = (key, value, ct) => store.SaveCheckpointAsync(job, key, value, ct),
            ReportResult = reportResult,
            InvokeHostAsync = host is null ? null : (operation, request, ct) => host.InvokeAsync(new HostCall(job), operation, request, ct)
        };
}
