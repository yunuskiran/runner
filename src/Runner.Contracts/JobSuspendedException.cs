namespace Runner.Contracts;

/// <summary>
/// Thrown by an in-process handler to give its worker slot back and continue later. The job returns to Pending until
/// <paramref name="resumeAtUtc"/>, does not use up an attempt, and keeps its checkpoints; any node may resume it, and the
/// handler then runs from the start again. Record progress with <see cref="JobContext.SaveCheckpointAsync"/> first.
/// </summary>
/// <param name="resumeAtUtc">Earliest UTC time to run again; it may be woken earlier.</param>
/// <param name="step">Short, secret-free name of the waiting step, shown in the job log.</param>
public sealed class JobSuspendedException(DateTime resumeAtUtc, string step) : Exception("The job is suspended")
{
    /// <summary>Earliest UTC time to run again.</summary>
    public DateTime ResumeAtUtc { get; } = resumeAtUtc;
    /// <summary>Name of the waiting step.</summary>
    public string Step { get; } = step;
}
