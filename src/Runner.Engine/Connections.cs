using System.Data.Common;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
namespace Runner.Engine;

/// <summary>Named HTTP and mail connections from configuration (section <c>Flows</c>). Flows, integrations and alerts use them.</summary>
public class ConnectorOptions
{
    public Dictionary<string, HttpConnection> Http { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, SmtpConnection> Smtp { get; set; } = new(StringComparer.Ordinal);
}

public sealed class HttpConnection
{
    public string BaseUrl { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxResponseBytes { get; set; } = 1024 * 1024;
    public bool Ready => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) && url.Scheme is "https" or "http";
}

public sealed class SmtpConnection
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "";
    public bool Ready => Host.Length > 0 && MailAddress.TryCreate(From, out _) && (EnableSsl || string.IsNullOrEmpty(UserName));
}

public interface IMailSender { Task SendAsync(SmtpConnection connection, MailMessage message, CancellationToken ct); }

public sealed class SmtpMailSender : IMailSender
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

/// <summary>A connection or secret value entered in the dashboard. Everything secret is in <see cref="SecretsCipher"/>, encrypted with the host's Data Protection keys.</summary>
public sealed class ConnectionRecord
{
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "{}";
    public string? SecretsCipher { get; set; }
    public int Revision { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public static class ConnectionKinds
{
    /// <summary><c>Secret</c> is a single value for applications; <c>Heartbeat</c> is the address of an outside monitor.</summary>
    public const string Database = "database", Http = "http", Mail = "mail", Secret = "secret", Heartbeat = "heartbeat";
    public const string HeartbeatName = "monitor";
    public static bool Known(string kind) => kind is Database or Http or Mail or Secret or Heartbeat;
}

/// <summary>The part of a connection that may be shown again. Which fields count depends on the kind.</summary>
public sealed record ConnectionDefinition
{
    /// <summary>Database: <c>Postgres</c> or <c>Mssql</c>.</summary>
    public string? Provider { get; init; }
    /// <summary>Database or mail server.</summary>
    public string? Server { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? UserName { get; init; }
    /// <summary>Further connection string settings, for example <c>Command Timeout=60</c>.</summary>
    public string? Options { get; init; }
    public bool TrustCertificate { get; init; }
    public string? BaseUrl { get; init; }
    public int? TimeoutSeconds { get; init; }
    public string? From { get; init; }
    public bool Encrypted { get; init; } = true;
    /// <summary>Heartbeat: minutes between two signals.</summary>
    public int? Minutes { get; init; }

    /// <summary>Where secrets of this connection are sent. A stored secret is not reused when this changes.</summary>
    internal string Destination => $"{Provider}|{Server?.ToLowerInvariant()}|{Port}|{BaseUrl}|{Encrypted}|{TrustCertificate}|{Options}";
}

/// <param name="Secrets">Names of the stored secret values, never the values.</param>
/// <param name="Readable">False when this server cannot decrypt them, for example after the key directory was lost.</param>
public sealed record ConnectionView(string Kind, string Name, ConnectionDefinition Definition, IReadOnlyList<string> Secrets, bool Readable, int Revision, DateTime UpdatedUtc);

/// <summary>Names of everything a job can refer to. <see cref="Databases"/> maps the name to its provider.</summary>
public sealed record ResourceNames(IReadOnlyDictionary<string, string> Databases, IReadOnlySet<string> Http, IReadOnlySet<string> Mail);

public enum ConnectionChange { Done, NotFound, Conflict, Configured, Full, InUse }

/// <summary>Connections from configuration together with those entered in the dashboard. Configuration wins for the same name.</summary>
public sealed partial class ConnectionCatalog(IOptions<OperationOptions> operations, IOptions<ConnectorOptions> connectors,
    IDbContextFactory<RunnerDb>? factory = null, IDataProtectionProvider? protection = null)
{
    public const int MaxConnections = 200, MaxDefinitionLength = 4000, MaxSecretLength = 8000;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")] private static partial Regex ConnectionName();
    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,100}$")] private static partial Regex HeaderName();

    // ---- Use -------------------------------------------------------------------------------------------------------

    public async Task<DatabaseConnection?> DatabaseAsync(string name, CancellationToken ct) => operations.Value.Connections.TryGetValue(name, out var configured) ? configured
        : await FindAsync(ConnectionKinds.Database, name, ct) is var (definition, secrets) ? ToDatabase(definition, secrets.GetValueOrDefault("password")) : null;

    public async Task<HttpConnection?> HttpAsync(string name, CancellationToken ct) => connectors.Value.Http.TryGetValue(name, out var configured) ? configured.Ready ? configured : null
        : await FindAsync(ConnectionKinds.Http, name, ct) is var (definition, secrets) ? ToHttp(definition, secrets) : null;

    public async Task<SmtpConnection?> MailAsync(string name, CancellationToken ct) => connectors.Value.Smtp.TryGetValue(name, out var configured) ? configured.Ready ? configured : null
        : await FindAsync(ConnectionKinds.Mail, name, ct) is var (definition, secrets) ? ToMail(definition, secrets.GetValueOrDefault("password")) : null;

    public async Task<(string Url, int Minutes)?> HeartbeatAsync(CancellationToken ct) => await FindAsync(ConnectionKinds.Heartbeat, ConnectionKinds.HeartbeatName, ct) is var (definition, secrets) && secrets.TryGetValue("url", out var url)
        ? (url, definition.Minutes ?? 1) : null;

    /// <summary>
    /// A value for an application: <c>secret/NAME</c>, or <c>connection/NAME</c> for the connection string of a database connection.
    /// The second list is what must not appear in logs.
    /// </summary>
    public async Task<(string Value, string[] Hidden)?> SecretAsync(string reference, CancellationToken ct)
    {
        if (reference.StartsWith("connection/", StringComparison.Ordinal))
            return await DatabaseAsync(reference["connection/".Length..], ct) is { } database ? Hide(database.ConnectionString) : null;
        if (!reference.StartsWith("secret/", StringComparison.Ordinal)) return null;
        var name = reference["secret/".Length..];
        if (operations.Value.Secrets.TryGetValue(name, out var configured)) return (configured, [configured]);
        return await FindAsync(ConnectionKinds.Secret, name, ct) is var (_, secrets) && secrets.TryGetValue("value", out var value) ? Hide(value) : null;

        // The password alone is hidden too: programs often print the parts of a connection string.
        static (string, string[]) Hide(string value)
        {
            try { return new DbConnectionStringBuilder { ConnectionString = value }.TryGetValue("password", out var password) && password is string { Length: >= 4 } text ? (value, [value, text]) : (value, [value]); }
            catch (ArgumentException) { return (value, [value]); }
        }
    }

    /// <summary>Everything an isolated child needs, decrypted; it has no database access of its own.</summary>
    public async Task<OperationOptions> ResolveAsync(OperationOptions options, CancellationToken ct)
    {
        var databases = new Dictionary<string, DatabaseConnection>(options.Connections, StringComparer.Ordinal);
        var secrets = new Dictionary<string, string>(options.Secrets, StringComparer.Ordinal);
        foreach (var record in await RecordsAsync(ct))
        {
            if (record.Kind is not (ConnectionKinds.Database or ConnectionKinds.Secret) || Decrypt(record) is not { } values) continue;
            if (record.Kind == ConnectionKinds.Secret) { if (values.TryGetValue("value", out var value)) secrets.TryAdd(record.Name, value); }
            else databases.TryAdd(record.Name, ToDatabase(Read(record), values.GetValueOrDefault("password")));
        }
        return new() { Connections = databases, Secrets = secrets, Applications = options.Applications, ApplicationFolders = options.ApplicationFolders };
    }

    public async Task<ResourceNames> NamesAsync(CancellationToken ct)
    {
        var databases = operations.Value.Connections.ToDictionary(x => x.Key, x => x.Value.Provider, StringComparer.Ordinal);
        var http = connectors.Value.Http.Where(x => x.Value.Ready).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var mail = connectors.Value.Smtp.Where(x => x.Value.Ready).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var record in await RecordsAsync(ct))
        {
            if (record.Kind == ConnectionKinds.Database) databases.TryAdd(record.Name, Read(record).Provider!);
            else if (record.Kind == ConnectionKinds.Http && !connectors.Value.Http.ContainsKey(record.Name)) http.Add(record.Name);
            else if (record.Kind == ConnectionKinds.Mail && !connectors.Value.Smtp.ContainsKey(record.Name)) mail.Add(record.Name);
        }
        return new(databases, http, mail);
    }

    private async Task<List<ConnectionRecord>> RecordsAsync(CancellationToken ct)
    {
        if (factory is null) return [];
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Connections.AsNoTracking().OrderBy(x => x.Kind).ThenBy(x => x.Name).Take(MaxConnections).ToListAsync(ct);
    }

    private async Task<(ConnectionDefinition Definition, Dictionary<string, string> Secrets)?> FindAsync(string kind, string name, CancellationToken ct)
    {
        if (factory is null) return null;
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Connections.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == kind && x.Name == name, ct) is { } record && Decrypt(record) is { } secrets ? (Read(record), secrets) : null;
    }

    private static ConnectionDefinition Read(ConnectionRecord record) => JsonSerializer.Deserialize<ConnectionDefinition>(record.DefinitionJson, JsonSerializerOptions.Web)!;
    // Kind and name are part of the key: a value copied to another row cannot be read there.
    private IDataProtector Protector(string kind, string name) => (protection ?? throw new InvalidOperationException("Data protection is not available")).CreateProtector("Runner.Connections.v1", kind, name);
    private Dictionary<string, string>? Decrypt(ConnectionRecord record)
    {
        if (record.SecretsCipher is null) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(Protector(record.Kind, record.Name).Unprotect(record.SecretsCipher)); }
        catch (CryptographicException) { return null; }
    }

    private static DatabaseConnection ToDatabase(ConnectionDefinition x, string? password)
    {
        if (x.Provider == "Postgres")
        {
            var postgres = new NpgsqlConnectionStringBuilder(x.Options) { Host = x.Server, Database = x.Database };
            if (x.Port is { } number) postgres.Port = number;
            if (!string.IsNullOrEmpty(x.UserName)) postgres.Username = x.UserName;
            if (password is not null) postgres.Password = password;
            return new() { Provider = "Postgres", ConnectionString = postgres.ConnectionString };
        }
        var builder = new SqlConnectionStringBuilder(x.Options) { DataSource = x.Port is { } port ? $"{x.Server},{port}" : x.Server, InitialCatalog = x.Database };
        if (x.TrustCertificate) builder.TrustServerCertificate = true;
        // Without a user name SQL Server uses the Windows account that Runner runs as.
        if (string.IsNullOrEmpty(x.UserName)) builder.IntegratedSecurity = true;
        else { builder.UserID = x.UserName; builder.Password = password ?? ""; }
        return new() { Provider = "Mssql", ConnectionString = builder.ConnectionString };
    }
    private static HttpConnection ToHttp(ConnectionDefinition x, Dictionary<string, string> headers) =>
        new() { BaseUrl = x.BaseUrl!, TimeoutSeconds = x.TimeoutSeconds ?? 30, Headers = new(headers, StringComparer.OrdinalIgnoreCase) };
    private static SmtpConnection ToMail(ConnectionDefinition x, string? password) =>
        new() { Host = x.Server!, Port = x.Port ?? 587, EnableSsl = x.Encrypted, UserName = x.UserName, Password = password, From = x.From! };

    // ---- Setup -----------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ConnectionView>> ListAsync(CancellationToken ct) => [.. (await RecordsAsync(ct)).Select(x =>
    {
        var secrets = Decrypt(x);
        return new ConnectionView(x.Kind, x.Name, Read(x), secrets is null ? [] : [.. secrets.Keys.Order(StringComparer.Ordinal)], secrets is not null, x.Revision, x.UpdatedUtc);
    })];

    public IReadOnlyList<(string Kind, string Name)> Configured => [.. operations.Value.Connections.Keys.Select(x => (ConnectionKinds.Database, x)),
        .. connectors.Value.Http.Keys.Select(x => (ConnectionKinds.Http, x)), .. connectors.Value.Smtp.Keys.Select(x => (ConnectionKinds.Mail, x)), .. operations.Value.Secrets.Keys.Select(x => (ConnectionKinds.Secret, x))];

    /// <param name="secrets">Every secret the connection has; a null value keeps the stored one.</param>
    /// <param name="revision">Zero creates the connection; otherwise the revision that was edited.</param>
    /// <exception cref="ArgumentException">The input is not valid; the message is for the operator and holds no secret.</exception>
    public async Task<ConnectionChange> SaveAsync(string kind, string name, ConnectionDefinition definition, IReadOnlyDictionary<string, string?> secrets, int revision, DateTime now, CancellationToken ct)
    {
        if (!ConnectionKinds.Known(kind)) throw new ArgumentException("Unknown kind of connection");
        if (!ConnectionName().IsMatch(name)) throw new ArgumentException("Use letters, digits, '.', '-' and '_' in the name (at most 64)");
        if (kind == ConnectionKinds.Heartbeat && name != ConnectionKinds.HeartbeatName) throw new ArgumentException("Unknown kind of connection");
        if (Configured.Contains((kind, name))) return ConnectionChange.Configured;
        await using var db = await factory!.CreateDbContextAsync(ct);
        var current = await db.Connections.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == kind && x.Name == name, ct);
        if (current is null ? revision != 0 : current.Revision != revision) return ConnectionChange.Conflict;
        var values = new Dictionary<string, string>(kind == ConnectionKinds.Http ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (secrets.Values.Any(x => x is null))
        {
            var stored = current is null ? null : Decrypt(current);
            if (current is not null && stored is not null && Read(current).Destination != definition.Destination)
                throw new ArgumentException("The address or its options changed. Enter the password or secret values again, so that they are not sent to another server by accident");
            foreach (var (key, value) in secrets) values[key] = value ?? stored?.GetValueOrDefault(key) ?? throw new ArgumentException("Enter the password or secret value");
        }
        else foreach (var (key, value) in secrets) values[key] = value!;
        Check(kind, definition, values);
        var json = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web);
        if (json.Length > MaxDefinitionLength || values.Sum(x => x.Key.Length + x.Value.Length) > MaxSecretLength) throw new ArgumentException("The connection is too long");
        var cipher = values.Count == 0 ? null : Protector(kind, name).Protect(JsonSerializer.Serialize(values));
        if (current is not null)
            return await db.Connections.Where(x => x.Kind == kind && x.Name == name && x.Revision == revision).ExecuteUpdateAsync(s => s.SetProperty(x => x.DefinitionJson, json)
                .SetProperty(x => x.SecretsCipher, cipher).SetProperty(x => x.UpdatedUtc, now).SetProperty(x => x.Revision, x => x.Revision + 1), ct) == 1 ? ConnectionChange.Done : ConnectionChange.Conflict;
        if (await db.Connections.CountAsync(ct) >= MaxConnections) return ConnectionChange.Full;
        db.Connections.Add(new ConnectionRecord { Kind = kind, Name = name, DefinitionJson = json, SecretsCipher = cipher, Revision = 1, UpdatedUtc = now });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            if (await db.Connections.AnyAsync(x => x.Kind == kind && x.Name == name, ct)) return ConnectionChange.Conflict;
            throw;
        }
        await RefreshPlacementAsync(db, kind, ct);
        return ConnectionChange.Done;
    }

    /// <summary>Removes a connection unless an application, a database schedule or an alert recipient still names it.</summary>
    public async Task<ConnectionChange> DeleteAsync(string kind, string name, CancellationToken ct)
    {
        await using var db = await factory!.CreateDbContextAsync(ct);
        if (kind is ConnectionKinds.Secret or ConnectionKinds.Database)
        {
            var reference = (kind == ConnectionKinds.Secret ? "secret/" : "connection/") + name;
            foreach (var json in await db.Applications.AsNoTracking().Select(x => x.DefinitionJson).ToListAsync(ct))
                if (JsonSerializer.Deserialize<ApplicationDefinition>(json, JsonSerializerOptions.Web)! is var application && (application.SecretSettings.ContainsValue(reference) ||
                    application.Trial?.SecretSettings.ContainsValue(reference) == true || (kind == ConnectionKinds.Database && (application.Check?.Connection == name || application.Before?.Databases.Contains(name) == true)))) return ConnectionChange.InUse;
        }
        if (kind == ConnectionKinds.Database)
            foreach (var payload in await db.Schedules.AsNoTracking().Where(x => x.Type == "runner.database").Select(x => x.Payload).ToListAsync(ct))
                if (JsonSerializer.Deserialize<DatabaseRequest>(payload, JsonSerializerOptions.Web)?.Connection == name) return ConnectionChange.InUse;
        if (kind == ConnectionKinds.Mail)
            foreach (var json in await db.AlertRoutes.AsNoTracking().Select(x => x.DefinitionJson).ToListAsync(ct))
                if (JsonSerializer.Deserialize<AlertRouteDefinition>(json, JsonSerializerOptions.Web)!.Connection == name) return ConnectionChange.InUse;
        if (await db.Connections.Where(x => x.Kind == kind && x.Name == name).ExecuteDeleteAsync(ct) == 0) return ConnectionChange.NotFound;
        await RefreshPlacementAsync(db, kind, ct);
        return ConnectionChange.Done;
    }

    // Packages can require a database connection; nodes compute where they may run when this marker changes.
    private static Task RefreshPlacementAsync(RunnerDb db, string kind, CancellationToken ct) => kind != ConnectionKinds.Database ? Task.CompletedTask
        : db.ClusterLeases.Where(x => x.Name == "packages").ExecuteUpdateAsync(s => s.SetProperty(x => x.Owner, Guid.NewGuid().ToString("N")), ct);

    private static void Check(string kind, ConnectionDefinition x, Dictionary<string, string> secrets)
    {
        static void Need(bool valid, string message) { if (!valid) throw new ArgumentException(message); }
        Need(secrets.All(s => s.Value.Length > 0), "Enter the password or secret value");
        Need(x.Port is null or (>= 1 and <= 65535), "The port must be between 1 and 65535");
        Need(kind == ConnectionKinds.Http || secrets.Keys.All(s => s == (kind is ConnectionKinds.Database or ConnectionKinds.Mail ? "password" : kind == ConnectionKinds.Heartbeat ? "url" : "value")), "Unknown secret value");
        switch (kind)
        {
            case ConnectionKinds.Database:
                Need(x.Provider is "Postgres" or "Mssql", "Choose PostgreSQL or SQL Server");
                Need(!string.IsNullOrWhiteSpace(x.Server) && !string.IsNullOrWhiteSpace(x.Database), "Enter the server and the database");
                Need(string.IsNullOrEmpty(x.UserName) == (secrets.Count == 0), "Enter both a user name and a password, or neither");
                bool own;
                try
                {
                    own = x.Provider == "Postgres"
                        ? new NpgsqlConnectionStringBuilder(x.Options) is var p && p.Host is null or "" && p.Database is null or "" && p.Username is null or "" && p.Password is null or ""
                        : new SqlConnectionStringBuilder(x.Options) is var m && (m.DataSource + m.InitialCatalog + m.UserID + m.Password).Length == 0;
                }
                catch (Exception e) when (e is ArgumentException or FormatException) { throw new ArgumentException("The further settings are not valid. Write them as Name=value; Name=value"); }
                Need(own, "Enter the server, database, user name and password in their own fields, not in the further settings");
                break;
            case ConnectionKinds.Http:
                Need(Uri.TryCreate(x.BaseUrl, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.UserInfo.Length == 0 && url.Query.Length == 0, "Enter an address such as https://api.example.com/v1");
                Need(x.TimeoutSeconds is null or (>= 1 and <= 300), "The time limit must be between 1 and 300 seconds");
                Need(secrets.Count <= 20 && secrets.All(h => HeaderName().IsMatch(h.Key) && !h.Value.Any(char.IsControl)), "A header name or value is not valid");
                break;
            case ConnectionKinds.Mail:
                Need(!string.IsNullOrWhiteSpace(x.Server), "Enter the mail server");
                Need(MailAddress.TryCreate(x.From, out _), "Enter a valid sender address");
                Need(string.IsNullOrEmpty(x.UserName) == (secrets.Count == 0), "Enter both a user name and a password, or neither");
                Need(x.Encrypted || secrets.Count == 0, "A user name and password are only sent over an encrypted connection");
                break;
            case ConnectionKinds.Heartbeat:
                Need(secrets.TryGetValue("url", out var target) && Uri.TryCreate(target, UriKind.Absolute, out var monitor) && monitor.Scheme is "https" or "http", "Enter the address that the monitoring service gave you");
                Need(x.Minutes is >= 1 and <= 1440, "The interval must be between 1 and 1440 minutes");
                break;
            default: Need(secrets.Count == 1, "Enter the secret value"); break;
        }
    }
}
