using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Npgsql;
using Runner.Contracts;
namespace Runner.Engine;

public sealed class OperationOptions
{
    public Dictionary<string, DatabaseConnection> Connections { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ApplicationDefinition> Applications { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Values that applications receive through <see cref="ApplicationDefinition.SecretSettings"/>.</summary>
    public Dictionary<string, string> Secrets { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Folders in which administrators may choose programs in the dashboard. Empty allows every folder.</summary>
    public string[] ApplicationFolders { get; set; } = [];
    /// <summary>Where the last working versions of programs are kept. Several servers can share one folder.</summary>
    public string VersionsFolder { get; set; } = "data/versions";
    /// <summary>Folders that may be watched for arriving files. Empty means the same as <see cref="ApplicationFolders"/>.</summary>
    public string[] FileFolders { get; set; } = [];

    /// <summary>Whether a path is one of the folders or below it; no folders allow every path.</summary>
    internal static bool Inside(string[] folders, string path)
    {
        if (folders.Length == 0) return true;
        var full = Path.GetFullPath(path); var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return folders.Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(x)))
            .Any(x => full.Equals(x, comparison) || full.StartsWith(Path.EndsInDirectorySeparator(x) ? x : x + Path.DirectorySeparatorChar, comparison));
    }
}
public sealed class DatabaseConnection
{
    public string Provider { get; set; } = "Postgres";
    public string ConnectionString { get; set; } = "";
}
public sealed record DatabaseRequest(string Connection, string CommandText, JsonElement Parameters = default,
    string Mode = "execute", int TimeoutSeconds = 30, int MaxRows = 100,
    Dictionary<string, string>? ParameterTypes = null, string CommandType = "Text");
public sealed record DatabaseResult(int? AffectedRows, object? Scalar, List<Dictionary<string, object?>>? Rows, bool Truncated);
/// <summary>A job operation failure with a stable code; plugins observe it as <see cref="Runner.Contracts.RunnerOperationException"/>.</summary>
public sealed class JobExecutionException(string code) : Runner.Contracts.RunnerOperationException(code);

public sealed class DatabaseCommands(IOptions<OperationOptions> options, ConnectionCatalog? catalog = null)
{
    public async Task<bool> IsValidAsync(DatabaseRequest? request, CancellationToken ct) => IsValid(request, request?.Connection is null ? null : await FindAsync(request.Connection, ct));
    private async Task<DatabaseConnection?> FindAsync(string name, CancellationToken ct) => catalog is null ? options.Value.Connections.GetValueOrDefault(name) : await catalog.DatabaseAsync(name, ct);
    private static bool IsValid(DatabaseRequest? request, DatabaseConnection? connection) => request is not null && connection is not null &&
        connection.Provider is "Postgres" or "Mssql" && !string.IsNullOrWhiteSpace(connection.ConnectionString) &&
        !string.IsNullOrWhiteSpace(request.CommandText) && Encoding.UTF8.GetByteCount(request.CommandText) <= 32768 &&
        request.Mode is "execute" or "query" or "scalar" && request.CommandType is "Text" or "StoredProcedure" &&
        request.TimeoutSeconds is >= 1 and <= 300 && request.MaxRows is >= 1 and <= 1000 &&
        request.Parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object &&
        (request.Parameters.ValueKind != JsonValueKind.Object || request.Parameters.EnumerateObject().Count() <= 100);

    public static DbConnection CreateConnection(DatabaseConnection definition) => definition.Provider switch
    {
        "Postgres" => new NpgsqlConnection(definition.ConnectionString),
        "Mssql" => new SqlConnection(definition.ConnectionString),
        _ => throw new JobExecutionException("unsupported_database_provider")
    };

    // Anonymous objects make parameterized database calls convenient from Roslyn scripts.
    public Task<DatabaseResult> ExecuteAsync(string connection, string commandText, object? parameters = null,
        string mode = "execute", CancellationToken cancellationToken = default) =>
        RunAsync(new DatabaseRequest(connection, commandText, JsonSerializer.SerializeToElement(parameters), mode), cancellationToken);

    public async Task<DatabaseResult> RunAsync(DatabaseRequest request, CancellationToken ct)
    {
        var definition = request.Connection is null ? null : await FindAsync(request.Connection, ct);
        if (!IsValid(request, definition)) throw new JobExecutionException("invalid_database_operation");
        await using var connection = CreateConnection(definition!);
        await using var command = connection.CreateCommand();
        command.CommandText = request.CommandText;
        command.CommandTimeout = request.TimeoutSeconds;
        command.CommandType = Enum.Parse<CommandType>(request.CommandType);
        if (request.Parameters.ValueKind == JsonValueKind.Object)
            foreach (var parameter in request.Parameters.EnumerateObject())
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(parameter.Name, "^[A-Za-z_][A-Za-z0-9_]{0,63}$"))
                    throw new JobExecutionException("invalid_parameter_name");
                var p = command.CreateParameter();
                p.ParameterName = "@" + parameter.Name;
                p.Value = ParameterValue(parameter.Value);
                if (request.ParameterTypes?.TryGetValue(parameter.Name, out var type) == true)
                {
                    if (!Enum.TryParse<DbType>(type, false, out var dbType) || !Enum.IsDefined(dbType))
                        throw new JobExecutionException("invalid_parameter_type");
                    p.DbType = dbType;
                    p.Value = ConvertTyped(p.Value, dbType);
                }
                command.Parameters.Add(p);
            }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget = TimeSpan.FromSeconds(request.TimeoutSeconds);
        timeout.CancelAfter(budget);
        var elapsed = Stopwatch.StartNew();
        DatabaseResult Finish(DatabaseResult result)
        {
            ct.ThrowIfCancellationRequested();
            timeout.Token.ThrowIfCancellationRequested();
            if (elapsed.Elapsed >= budget) throw new JobExecutionException("database_timeout");
            return result;
        }
        try
        {
            await connection.OpenAsync(timeout.Token);
            if (request.Mode == "execute") return Finish(new(await command.ExecuteNonQueryAsync(timeout.Token), null, null, false));
            if (request.Mode == "scalar") return Finish(new(null, CleanValue(await command.ExecuteScalarAsync(timeout.Token)), null, false));
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, timeout.Token);
            var rows = new List<Dictionary<string, object?>>();
            var bytes = 0;
            while (await reader.ReadAsync(timeout.Token))
            {
                if (rows.Count == request.MaxRows) return Finish(new(null, null, rows, true));
                var row = new Dictionary<string, object?>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    var key = reader.GetName(i);
                    if (row.ContainsKey(key)) key += "_" + i;
                    row[key] = CleanValue(reader.GetValue(i));
                }
                bytes += JsonSerializer.SerializeToUtf8Bytes(row).Length;
                if (bytes > 48000) return Finish(new(null, null, rows, true));
                rows.Add(row);
            }
            return Finish(new(null, null, rows, false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new JobExecutionException("database_timeout"); }
        catch (DbException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (DbException) when (timeout.IsCancellationRequested || elapsed.Elapsed >= budget) { throw new JobExecutionException("database_timeout"); }
        catch (SqlException e) when (e.Number == -2) { throw new JobExecutionException("database_timeout"); }
        catch (NpgsqlException e) when (e.InnerException is TimeoutException) { throw new JobExecutionException("database_timeout"); }
        catch (DbException) { throw new JobExecutionException("database_command_failed"); }
    }
    private static object ParameterValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => DBNull.Value,
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => true, JsonValueKind.False => false,
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? (object)integer : value.GetDecimal(),
        _ => throw new JobExecutionException("parameter_must_be_scalar")
    };
    private static object ConvertTyped(object value, DbType type)
    {
        if (value == DBNull.Value) return value;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        return type switch
        {
            DbType.Guid => Guid.Parse(Convert.ToString(value, culture)!),
            DbType.Date or DbType.DateTime or DbType.DateTime2 => DateTime.Parse(Convert.ToString(value, culture)!, culture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
            DbType.DateTimeOffset => DateTimeOffset.Parse(Convert.ToString(value, culture)!, culture),
            DbType.Int16 => Convert.ToInt16(value, culture), DbType.Int32 => Convert.ToInt32(value, culture),
            DbType.Int64 => Convert.ToInt64(value, culture), DbType.Decimal => Convert.ToDecimal(value, culture),
            DbType.Boolean => Convert.ToBoolean(value, culture), DbType.Binary => Convert.FromBase64String(Convert.ToString(value, culture)!),
            _ => value
        };
    }
    private static object? CleanValue(object? value) => value is null or DBNull ? null : value;
}
