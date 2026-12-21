using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Flows;
using Xunit;
namespace Runner.Tests;

public sealed partial class StoreTests
{
    private FlowLauncher Launcher(int maxPending = 100000) => new(
        [new FlowPayloadValidator(new FlowConnectors(new FakeApi(), Options.Create(new FlowOptions()), new FakeMail()), Options.Create(new OperationOptions()))],
        Options.Create(new RunnerOptions { MaxPendingJobs = maxPending }));

    private async Task AddFlow(string name = "orders.sync", int version = 1, bool enabled = true)
    {
        await using var db = factory.CreateDbContext();
        db.Set<FlowRecord>().Add(new FlowRecord { Name = name, Version = version, Enabled = enabled, DefinitionJson = """{"actions":[{"name":"a","type":"compose","value":1}]}""" });
        await db.SaveChangesAsync();
    }

    [Fact] public async Task Run_endpoint_enqueues_pinned_version()
    {
        await AddFlow();
        await using var db = factory.CreateDbContext();
        var launch = await Launcher().EnqueueAsync(db, "orders.sync", 1, JsonNode.Parse("""{"id":7}"""), null, null, now, default);
        Assert.Equal((201, null), (launch.Status, launch.Error));
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal((FlowJobHandler.JobType, now), (job.Type, job.AvailableUtc));
        var payload = JsonNode.Parse(job.Payload)!;
        Assert.Equal(("orders.sync", 1, 7), (payload["flow"]!.GetValue<string>(), payload["version"]!.GetValue<int>(), payload["input"]!["id"]!.GetValue<int>()));
        Assert.NotEqual(default, job.PriorityUtc);
    }

    [Fact] public async Task Launcher_rejects_unknown_disabled_or_non_object_input()
    {
        await AddFlow("off", enabled: false);
        await using var db = factory.CreateDbContext();
        Assert.Equal(400, (await Launcher().EnqueueAsync(db, "missing", 1, null, null, null, now, default)).Status);
        Assert.Equal(400, (await Launcher().EnqueueAsync(db, "off", 1, null, null, null, now, default)).Status);
        await AddFlow();
        Assert.Equal(400, (await Launcher().EnqueueAsync(db, "orders.sync", 1, JsonNode.Parse("[1]"), null, null, now, default)).Status);
        Assert.Equal(0, await db.Jobs.CountAsync());
    }

    [Fact] public async Task Launcher_respects_capacity()
    {
        await AddFlow();
        for (var i = 0; i < 100; i++) await Add();
        await using var db = factory.CreateDbContext();
        var launch = await Launcher(maxPending: 100).EnqueueAsync(db, "orders.sync", 1, null, null, null, now, default);
        Assert.Equal((409, "Outstanding job capacity reached"), (launch.Status, launch.Error));
    }

    [Fact] public async Task Launcher_idempotency_returns_existing()
    {
        await AddFlow();
        await using var db = factory.CreateDbContext();
        var first = await Launcher().EnqueueAsync(db, "orders.sync", 1, JsonNode.Parse("""{"id":1}"""), "hook:demo:abc", null, now, default);
        var again = await Launcher().EnqueueAsync(db, "orders.sync", 1, JsonNode.Parse("""{"id":1}"""), "hook:demo:abc", null, now, default);
        Assert.Equal((201, 200, first.Job!.Id), (first.Status, again.Status, again.Job!.Id));
        Assert.Equal(409, (await Launcher().EnqueueAsync(db, "orders.sync", 1, JsonNode.Parse("""{"id":2}"""), "hook:demo:abc", null, now, default)).Status);
        Assert.Equal(1, await db.Jobs.CountAsync());
    }
}

public sealed class FlowWebhookTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private const string Secret = "s3cret-for-tests";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"order":7}""");

    private static string Sign(DateTime at, byte[] body, string secret = Secret)
    {
        var t = new DateTimeOffset(at).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + ".").Concat(body).ToArray());
        return $"t={t},v1={Convert.ToHexStringLower(mac)}";
    }

    [Fact] public void Webhook_valid_signature()
    {
        Assert.True(FlowWebhooks.Verify(Secret, Sign(Now.AddSeconds(-30), Body), Body, Now, out var digest));
        Assert.Equal(64, digest.Length);
    }

    [Fact] public void Webhook_old_signature_rejected()
    {
        Assert.False(FlowWebhooks.Verify(Secret, Sign(Now.AddSeconds(-301), Body), Body, Now, out _));
        Assert.False(FlowWebhooks.Verify(Secret, Sign(Now.AddSeconds(301), Body), Body, Now, out _));
    }

    [Fact] public void Webhook_bad_signature_rejected()
    {
        Assert.False(FlowWebhooks.Verify(Secret, Sign(Now, Body, "other"), Body, Now, out _));
        Assert.False(FlowWebhooks.Verify(Secret, Sign(Now, Encoding.UTF8.GetBytes("""{"order":8}""")), Body, Now, out _));
        foreach (var header in new[] { null, "", "t=abc,v1=00", "v1=" + new string('0', 64), "t=1" })
            Assert.False(FlowWebhooks.Verify(Secret, header, Body, Now, out _));
    }

    [Fact] public void Webhook_duplicate_delivery_starts_one_run()
    {
        // The same signed delivery yields the same idempotency key; a new signature yields a new one.
        var header = Sign(Now, Body);
        Assert.True(FlowWebhooks.Verify(Secret, header, Body, Now, out var first));
        Assert.True(FlowWebhooks.Verify(Secret, header, Body, Now.AddSeconds(10), out var again));
        Assert.True(FlowWebhooks.Verify(Secret, Sign(Now.AddSeconds(1), Body), Body, Now, out var other));
        Assert.Equal(first, again); Assert.NotEqual(first, other);
        Assert.Equal("hook:demo:" + first, FlowWebhooks.IdempotencyKey("demo", first));
    }

    [Theory]
    [InlineData("schedule:x:1", true)] [InlineData("hook:demo:1", true)] [InlineData("dbqueue:a:b", true)] [InlineData("child:a:b", true)]
    [InlineData("order-7", false)] [InlineData("Schedule", false)] [InlineData(null, false)]
    public void Callers_cannot_use_the_runners_own_idempotency_keys(string? key, bool reserved) => Assert.Equal(reserved, Admission.ReservedKey(key));
}
