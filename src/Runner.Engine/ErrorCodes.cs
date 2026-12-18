using System.Text.RegularExpressions;
namespace Runner.Engine;

/// <summary>
/// Job error codes are persisted on jobs and attempts and appear in logs, alerts and the dashboard. Plugins can throw
/// <see cref="Runner.Contracts.RunnerOperationException"/> with any text, so only identifier-shaped codes are kept;
/// anything else (which could carry a message or a secret) is stored as <c>handler_failed</c>.
/// </summary>
public static partial class ErrorCodes
{
    public static string Safe(string? code) => code is not null && Identifier().IsMatch(code) ? code : "handler_failed";

    [GeneratedRegex("^[a-z0-9_.-]{1,64}$")]
    private static partial Regex Identifier();
}
