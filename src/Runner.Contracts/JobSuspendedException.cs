namespace Runner.Contracts;

/// <summary>
/// Thrown by an in-process handler to suspend its job durably: the job returns to Pending at <see cref="ResumeAtUtc"/>,
/// keeps its attempt and checkpoints, and any node may continue it. It is not a failure and raises no alert.
/// </summary>
/// <param name="resumeAtUtc">When the job becomes claimable again (UTC).</param>
/// <param name="step">The suspending step, for the job log (no payload data).</param>
public sealed class JobSuspendedException(DateTime resumeAtUtc, string step) : Exception($"Suspended until {resumeAtUtc:O}")
{
    /// <summary>When the job becomes claimable again (UTC).</summary>
    public DateTime ResumeAtUtc { get; } = resumeAtUtc;
    /// <summary>The suspending step.</summary>
    public string Step { get; } = step;
}
