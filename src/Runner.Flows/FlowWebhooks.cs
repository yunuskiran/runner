using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>One signed webhook (<c>Flows:Triggers:&lt;name&gt;</c>). The secret itself stays in the environment.</summary>
public sealed class FlowTrigger
{
    public string Flow { get; set; } = "";
    public int Version { get; set; }
    /// <summary>Name of the environment variable that holds the signing secret (at least 32 characters).</summary>
    public string SecretEnv { get; set; } = "";
}

public static class FlowWebhooks
{
    public const string Header = "X-Runner-Signature", RateLimitPolicy = "webhook";
    public const int MaxBodyBytes = 256 * 1024, MaxAgeSeconds = 300, MinSecretLength = 32;

    /// <summary>
    /// Checks <c>t=&lt;unix&gt;,v1=&lt;hex HMAC-SHA256(secret, t + "." + body)&gt;</c> and returns the canonical digest, or null.
    /// The digest identifies the delivery, so repeating the same signed request starts no second run.
    /// </summary>
    public static string? Verify(string secret, string? header, ReadOnlySpan<byte> body, DateTime now)
    {
        string? time = null, signature = null;
        foreach (var part in (header is { Length: <= 256 } ? header : "").Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("t=", StringComparison.Ordinal)) time ??= part[2..];
            else if (part.StartsWith("v1=", StringComparison.Ordinal)) signature ??= part[3..];
        }
        if (signature is not { Length: 64 } || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var unix)) return null;
        var age = new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds() - unix;
        if (age is > MaxAgeSeconds or < -MaxAgeSeconds) return null;
        var expected = Sign(secret, time, body);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature.ToLowerInvariant())) ? expected : null;
    }

    public static string Sign(string secret, string time, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.UTF8.GetBytes(time + ".")); hmac.AppendData(body);
        return Convert.ToHexStringLower(hmac.GetHashAndReset());
    }

    public static string Key(string trigger, string digest) => FlowLauncher.HookPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{trigger}:{digest}")));

    /// <summary>Reads at most <paramref name="limit"/> bytes; null when the body is larger.</summary>
    internal static async Task<byte[]?> ReadBodyAsync(HttpContext http, int limit, CancellationToken ct)
    {
        if (http.Request.ContentLength > limit) return null;
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = limit + 1;
        using var buffer = new MemoryStream(); var chunk = new byte[16384]; int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>An empty body means no input; anything else must be a JSON object.</summary>
    internal static bool TryParseInput(byte[] body, out JsonObject? input)
    {
        input = null;
        if (body.Length == 0) return true;
        try { input = JsonNode.Parse(body) as JsonObject; return input is not null; }
        catch (JsonException) { return false; }
    }

    public static void MapFlowWebhooks(this IEndpointRouteBuilder app) =>
        app.MapPost("/hooks/flows/{trigger}", async (string trigger, HttpContext http, IOptions<FlowOptions> options, FlowLauncher launcher,
            IDbContextFactory<RunnerDb> factory, ClusterClock clock, QueueSignals queue, CancellationToken ct) =>
        {
            if (!options.Value.Triggers.TryGetValue(trigger, out var config)) return Results.NotFound();
            var secret = config.SecretEnv.Length > 0 ? Environment.GetEnvironmentVariable(config.SecretEnv) : null;
            if (secret is not { Length: >= MinSecretLength }) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (await ReadBodyAsync(http, MaxBodyBytes, ct) is not { } body) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (Verify(secret, http.Request.Headers[Header], body, clock.UtcNow) is not { } digest) return Results.Unauthorized();
            if (!TryParseInput(body, out var input)) return Results.BadRequest(new { error = "The body must be a JSON object" });
            // A verified delivery is an authenticated write: its audit intent is stored before the run is queued.
            await using var db = await factory.CreateDbContextAsync(ct);
            var record = new AuditRecord { StartedUtc = clock.UtcNow, Actor = "webhook:" + trigger, AuthenticationType = "Webhook", Method = "POST", Path = "/hooks/flows/" + trigger, TraceId = http.TraceIdentifier };
            db.AuditRecords.Add(record); await db.SaveChangesAsync(ct);
            var launch = await launcher.EnqueueAsync(config.Flow, config.Version, input, Key(trigger, digest), null, 5, ct);
            var status = launch.Job is not null ? StatusCodes.Status202Accepted : StatusCodes.Status503ServiceUnavailable;
            var details = JsonSerializer.Serialize(new { resource = launch.Job is null ? null : $"/api/jobs/{launch.Job.Id}", change = new { config.Flow, config.Version } }, JsonSerializerOptions.Web);
            await db.AuditRecords.Where(x => x.Id == record.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CompletedUtc, clock.UtcNow).SetProperty(x => x.DetailsJson, details).SetProperty(x => x.StatusCode, status), CancellationToken.None);
            // The sender only learns that the run cannot start now (disabled flow, no capacity); it should deliver again later.
            if (launch.Job is null) return Results.StatusCode(status);
            queue.Pulse();
            return Results.Json(new { id = launch.Job.Id }, statusCode: status);
        }).RequireRateLimiting(RateLimitPolicy);
}
