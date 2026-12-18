using System.Text.Json;
using Runner.Contracts;
namespace Runner.DbQueue.Abstractions;

/// <summary>DbQueue access from a plugin's <see cref="JobContext"/>.</summary>
public static class JobContextExtensions
{
    /// <summary>The DbQueue of the running attempt. Requires a Runner host with the dbqueue module enabled.</summary>
    public static IDbQueue GetDbQueue(this JobContext context) =>
        new DbQueueClient(context.InvokeHostAsync ?? throw new InvalidOperationException("DbQueue requires a Runner host with the dbqueue module"));

    /// <summary>Reads the payload of a job started by a topic subscription.</summary>
    public static DbQueueDelivery ReadDelivery(this JobContext context) =>
        JsonSerializer.Deserialize<DbQueueDelivery>(context.Payload, DbQueueClient.Json) ?? throw new InvalidOperationException("Payload is not a DbQueue delivery");
}
