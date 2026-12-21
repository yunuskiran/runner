using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>
/// Signed webhook triggers: <c>POST /hooks/flows/{trigger}</c> with
/// <c>X-Runner-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256(secret, t + "." + body)&gt;</c>.
/// Signatures older or newer than five minutes are refused; the same delivery maps to one idempotency key, so a
/// redelivered webhook starts one run. There is no session; the secret comes from configuration, never from a request.
/// </summary>
public static class FlowWebhooks
{
    public const int MaxBodyBytes = 256 * 1024, MaxSkewSeconds = 300;
    public const string SignatureHeader = "X-Runner-Signature";

    public static bool Verify(string secret, string? header, ReadOnlySpan<byte> body, DateTime now, out string digest)
    {
        digest = "";
        if (string.IsNullOrEmpty(header) || secret.Length == 0) return false;
        string? t = null, v1 = null;
        foreach (var part in header.Split(','))
        {
            var pair = part.Trim().Split('=', 2);
            if (pair.Length != 2) return false;
            if (pair[0] == "t") t = pair[1]; else if (pair[0] == "v1") v1 = pair[1];
        }
        if (t is null || v1 is not { Length: 64 } || !long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        if (Math.Abs(new DateTimeOffset(now).ToUnixTimeSeconds() - seconds) > MaxSkewSeconds) return false;
        byte[] given;
        try { given = Convert.FromHexString(v1); } catch (FormatException) { return false; }
        var prefix = Encoding.UTF8.GetBytes(t + ".");
        var signed = new byte[prefix.Length + body.Length];
        prefix.CopyTo(signed, 0); body.CopyTo(signed.AsSpan(prefix.Length));
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);
        if (!CryptographicOperations.FixedTimeEquals(expected, given)) return false;
        digest = Convert.ToHexStringLower(expected);
        return true;
    }

    public static string IdempotencyKey(string trigger, string digest) => $"hook:{trigger}:{digest}";

    public static void MapFlowWebhooks(this IEndpointRouteBuilder app) =>
        app.MapPost("/hooks/flows/{trigger}", async (string trigger, HttpContext http, IOptions<FlowOptions> options, IConfiguration configuration,
            IDbContextFactory<RunnerDb> factory, FlowLauncher launcher, ClusterClock clock, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (!FlowParser.ActionName().IsMatch(trigger) || !options.Value.Triggers.TryGetValue(trigger, out var definition)) return Results.NotFound();
            var secret = configuration[definition.SecretEnv];
            if (string.IsNullOrEmpty(definition.SecretEnv) || string.IsNullOrEmpty(secret)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (http.Request.ContentLength > MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            // The host's global body limit is lower; the size is enforced below while reading.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBodyBytes + 1;
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, read);
            }
            var body = buffer.ToArray();
            if (!Verify(secret, http.Request.Headers[SignatureHeader].ToString(), body, clock.UtcNow, out var digest)) return Results.Unauthorized();
            JsonNode? input;
            try { input = body.Length == 0 ? null : JsonNode.Parse(body); } catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "Body must be a JSON object" }); }
            await using var db = await factory.CreateDbContextAsync(ct);
            var launch = await launcher.EnqueueAsync(db, definition.Flow, definition.Version, input, IdempotencyKey(trigger, digest), null, clock.UtcNow, ct);
            if (launch.Job is null)
            {
                logs.CreateLogger("Runner.Flows.Webhooks").LogWarning("Webhook trigger {Trigger} refused: {Status}", trigger, launch.Status);
                return Results.Json(new { error = launch.Error }, statusCode: launch.Status);
            }
            return Results.Json(new { id = launch.Job.Id }, statusCode: StatusCodes.Status202Accepted);
        });
}
