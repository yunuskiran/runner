using Microsoft.Extensions.Logging;
namespace Runner.Engine;

/// <summary>
/// Tells an outside monitor that Runner works. The monitor raises the alarm when the signals stop, which Runner itself could
/// not do. Sent by the scheduling node after a successful cycle, so it also stops when the database cannot be reached.
/// </summary>
public sealed class LifeSignal(ConnectionCatalog connections, IHttpClientFactory clients, ILogger<LifeSignal> log)
{
    public const string ClientName = "runner-heartbeat";
    private DateTime check, sent;
    private Task sending = Task.CompletedTask;

    /// <summary>Returns at once; a slow monitor must not delay schedules.</summary>
    public Task Beat(DateTime now, CancellationToken ct)
    {
        if (now < check || !sending.IsCompleted) return sending;
        check = now.AddSeconds(30);
        return sending = BeatAsync(now, ct);
    }

    private async Task BeatAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            if (await connections.HeartbeatAsync(ct) is not var (url, minutes) || now < sent.AddMinutes(minutes).AddSeconds(-15)) return;
            if (await SendAsync(url, ct) is { } problem) log.LogWarning("The outside monitor could not be reached: {Problem}", problem);
            else sent = now;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { log.LogWarning("The signal for the outside monitor failed: {ErrorType}", e.GetType().Name); }
    }

    /// <summary>What went wrong, or null. Never contains the address: it is the monitor's only protection.</summary>
    public async Task<string?> SendAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await clients.CreateClient(ClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode ? null : "the monitor answered with status " + (int)response.StatusCode;
        }
        catch (HttpRequestException) { return "no connection"; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "no answer within 10 seconds"; }
    }
}
