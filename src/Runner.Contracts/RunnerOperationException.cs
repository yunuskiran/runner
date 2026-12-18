namespace Runner.Contracts;

/// <summary>
/// A host operation failed with a stable, secret-free error code (for example <c>dbqueue_unknown_queue</c>). When a plugin
/// lets it escape, the attempt fails with that code.
/// </summary>
/// <param name="code">The stable error code.</param>
public class RunnerOperationException(string code) : Exception(code)
{
    /// <summary>The stable error code.</summary>
    public string Code { get; } = code;
}
