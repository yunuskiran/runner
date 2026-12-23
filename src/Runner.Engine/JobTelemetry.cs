using System.Diagnostics;
namespace Runner.Engine;

/// <summary>Tags on the <c>job.execute</c> span: IDs, type, attempt and outcome codes only, never payloads or results.</summary>
public static class JobTelemetry
{
    public static void Begin(Activity? activity, Job job) =>
        activity?.SetTag("runner.job.id", job.Id.ToString()).SetTag("runner.job.type", job.Type).SetTag("runner.job.attempt", job.Attempts);

    /// <summary><paramref name="outcome"/> is <c>succeeded</c> or a safe error code (<c>handler_failed</c>, <c>lease_lost</c>, …).</summary>
    public static void End(Activity? activity, string outcome)
    {
        if (activity is null) return;
        activity.SetTag("runner.outcome", outcome);
        if (outcome is not ("succeeded" or "suspended")) activity.SetTag("runner.error_code", outcome).SetStatus(ActivityStatusCode.Error);
    }
}
