using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Runner.Engine;
namespace Runner.Flows;

/// <summary>Named connector resources. Base addresses, credentials and headers live here, never in flow definitions or payloads.</summary>
public sealed class FlowOptions
{
    public Dictionary<string, HttpConnection> Http { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, SmtpConnection> Smtp { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Signed webhook triggers by name (<c>POST /hooks/flows/{name}</c>).</summary>
    public Dictionary<string, FlowTrigger> Triggers { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A signed webhook trigger. The secret is read from the configuration key <see cref="SecretEnv"/> (an environment variable).</summary>
public sealed class FlowTrigger
{
    public string Flow { get; set; } = "";
    public int Version { get; set; }
    public string SecretEnv { get; set; } = "";
}

public sealed class HttpConnection
{
    public string BaseUrl { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxResponseBytes { get; set; } = 1024 * 1024;
}

public sealed class SmtpConnection
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "";
}

public sealed record HttpCall(string Connection, string Method, string Path, IReadOnlyDictionary<string, string> Query, JsonNode? Body);
public sealed record MailMessageRequest(string Connection, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Body, bool Html, string IdempotencyKey);

public interface IFlowMailSender { Task SendAsync(SmtpConnection connection, MailMessage message, CancellationToken ct); }

public sealed class SmtpMailSender : IFlowMailSender
{
    public async Task SendAsync(SmtpConnection connection, MailMessage message, CancellationToken ct)
    {
        using var client = new SmtpClient(connection.Host, connection.Port) { EnableSsl = connection.EnableSsl, DeliveryMethod = SmtpDeliveryMethod.Network };
        // Never send SMTP credentials in clear text: a connection with a user name must use TLS.
        if (!string.IsNullOrEmpty(connection.UserName) && !connection.EnableSsl) throw new JobExecutionException("flow_smtp_credentials_require_tls");
        if (!string.IsNullOrEmpty(connection.UserName)) client.Credentials = new NetworkCredential(connection.UserName, connection.Password);
        await client.SendMailAsync(message, ct);
    }
}

public sealed class FlowConnectors(IHttpClientFactory http, IOptions<FlowOptions> options, IFlowMailSender mail)
{
    public const string HttpClientName = "runner.flows";

    public bool HasHttp(string name) => options.Value.Http.TryGetValue(name, out var c) && Uri.TryCreate(c.BaseUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";
    public bool HasSmtp(string name) => options.Value.Smtp.TryGetValue(name, out var c) && c.Host.Length > 0 && MailAddress.TryCreate(c.From, out _) && (c.EnableSsl || string.IsNullOrEmpty(c.UserName));
    public IEnumerable<object> Describe() =>
        options.Value.Http.Select(x => (object)new { name = x.Key, kind = "http", ready = HasHttp(x.Key) })
            .Concat(options.Value.Smtp.Select(x => (object)new { name = x.Key, kind = "smtp", ready = HasSmtp(x.Key) }));

    /// <summary>Resolves a relative path strictly under the connection base address; rejects scheme, host, port or parent escapes.</summary>
    public static Uri ResolveUri(string baseUrl, string path, IReadOnlyDictionary<string, string> query)
    {
        var root = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
        if (path.Contains("://", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\'))
            throw new JobExecutionException("http_path_not_relative");
        var target = new Uri(root, path.TrimStart('/'));
        if (target.Scheme != root.Scheme || !string.Equals(target.Host, root.Host, StringComparison.OrdinalIgnoreCase) || target.Port != root.Port ||
            !target.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal))
            throw new JobExecutionException("http_path_outside_connection");
        if (query.Count == 0) return target;
        var extra = string.Join('&', query.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        return new UriBuilder(target) { Query = string.IsNullOrEmpty(target.Query) ? extra : target.Query.TrimStart('?') + "&" + extra }.Uri;
    }

    public async Task<JsonObject> SendHttpAsync(HttpCall call, CancellationToken ct)
    {
        if (!options.Value.Http.TryGetValue(call.Connection, out var connection) || !HasHttp(call.Connection)) throw new JobExecutionException("http_connection_not_configured");
        using var request = new HttpRequestMessage(new HttpMethod(call.Method), ResolveUri(connection.BaseUrl, call.Path, call.Query));
        foreach (var header in connection.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (call.Body is not null) request.Content = new StringContent(call.Body.ToJsonString(), Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 300)));
        try
        {
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var limit = Math.Clamp(connection.MaxResponseBytes, 1024, 16 * 1024 * 1024);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384]; int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > limit) throw new JobExecutionException("http_response_too_large");
                buffer.Write(chunk, 0, read);
            }
            var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            JsonNode? body;
            try { body = text.Length == 0 ? null : JsonNode.Parse(text); }
            catch (JsonException) { body = JsonValue.Create(text); }
            return new JsonObject { ["status"] = (int)response.StatusCode, ["body"] = body };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new JobExecutionException("http_timeout"); }
        catch (HttpRequestException) { throw new JobExecutionException("http_request_failed"); }
    }

    public async Task SendMailAsync(MailMessageRequest request, CancellationToken ct)
    {
        if (!options.Value.Smtp.TryGetValue(request.Connection, out var connection) || !HasSmtp(request.Connection)) throw new JobExecutionException("smtp_connection_not_configured");
        using var message = new MailMessage { From = new MailAddress(connection.From), Subject = request.Subject, Body = request.Body, IsBodyHtml = request.Html };
        try
        {
            foreach (var to in request.To) message.To.Add(new MailAddress(to));
            foreach (var cc in request.Cc) message.CC.Add(new MailAddress(cc));
        }
        catch (FormatException) { throw new JobExecutionException("mail_invalid_recipient"); }
        // Delivery is at least once; receivers can deduplicate on this stable header across retries.
        message.Headers.Add("X-Runner-Idempotency-Key", request.IdempotencyKey);
        try { await mail.SendAsync(connection, message, ct); }
        catch (SmtpException) { throw new JobExecutionException("mail_send_failed"); }
    }
}
