using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Engine.Packaging;
using Xunit;
namespace Runner.Tests;

public sealed class PayloadSchemaTests
{
    private const string Sample = """
        {"type":"object","required":["customer"],"additionalProperties":false,"properties":{
          "customer":{"type":"string","minLength":2,"maxLength":5,"title":"Customer"},"count":{"type":"integer","minimum":1,"maximum":10,"default":1},
          "rate":{"type":"number"},"region":{"type":"string","enum":["eu","us"]},"dry":{"type":"boolean"},"day":{"type":"string","format":"date"},"at":{"type":"string","format":"date-time"}}}
        """;
    private static JsonElement Json(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }

    [Theory]
    [InlineData("""{"customer":"ab","count":10,"rate":1.5,"region":"eu","dry":true,"day":"2026-02-28","at":"2026-02-28T10:00:00Z"}""", null)]
    [InlineData("""{}""", "required")] [InlineData("""{"customer":null}""", "must be a string")] [InlineData("""{"customer":"a"}""", "at least 2")]
    [InlineData("""{"customer":"abcdef"}""", "at most 5")] [InlineData("""{"customer":"ab","count":0}""", "at least 1")] [InlineData("""{"customer":"ab","count":1.5}""", "whole number")]
    [InlineData("""{"customer":"ab","count":"1"}""", "whole number")] [InlineData("""{"customer":"ab","region":"secret-value"}""", "declared values")]
    [InlineData("""{"customer":"ab","dry":"yes"}""", "boolean")] [InlineData("""{"customer":"ab","day":"2026-02-30"}""", "yyyy-MM-dd")]
    [InlineData("""{"customer":"ab","at":"tomorrow"}""", "ISO 8601")] [InlineData("""{"customer":"ab","other":1}""", "does not declare")]
    public void Payloads_are_checked_without_echoing_values(string payload, string? expected)
    {
        var error = new PayloadSchema(Json(Sample)).Validate(Json(payload));
        if (expected is null) Assert.Null(error); else { Assert.Contains(expected, error); Assert.DoesNotContain("secret-value", error); }
    }

    [Theory]
    [InlineData("""{"type":"array"}""")] [InlineData("""{"type":"object","properties":{"a":{"type":"object"}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","pattern":"x"}}}""")] [InlineData("""{"type":"object","allOf":[]}""")]
    [InlineData("""{"type":"object","required":["missing"]}""")] [InlineData("""{"type":"object","properties":{"a":{"type":"integer","default":"x"}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"integer","minimum":5,"maximum":1}}}""")] [InlineData("""{"type":"object","properties":{"a":{"type":"string","enum":[1]}}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"number","minimum":"1"}}}""")] [InlineData("""{"type":"object","properties":{"a":{"type":"string","minLength":1.5}}}""")]
    public void Unsupported_or_inconsistent_schemas_are_refused(string schema) =>
        Assert.Throws<PackageException>(() => PluginManifest.Parse($$"""{"payloadSchema":{{schema}}}"""));

    [Fact] public void Manifest_without_a_schema_still_parses() => Assert.Null(PluginManifest.Parse("""{"payloadSchema":null}""").Schema());
}

public sealed partial class StoreTests
{
    [Fact] public async Task Pinning_a_package_version_enforces_its_payload_schema()
    {
        var packages = PackageService();
        PackageFile[] files = [.. FixtureFiles().Where(x => x.Path != "runner.manifest.json"),
            new("runner.manifest.json", """{"payloadSchema":{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}}"""u8.ToArray())];
        await packages.InstallAsync("company.echo", "1.0.0", "Runner.SamplePlugin.dll", null, files, default);
        await packages.SetChannelAsync("company.echo", "1.0.0", true, 0, default);
        using var good = JsonDocument.Parse("""{"packageId":"company.echo","payload":{"name":"x"}}"""); using var bad = JsonDocument.Parse("""{"packageId":"company.echo","payload":{}}""");
        Assert.Equal("1.0.0", (await packages.PinAsync(good.RootElement, default)).Version);
        Assert.Contains("'name' is required", (await Assert.ThrowsAsync<PackageException>(() => packages.PinAsync(bad.RootElement, default))).Message);
    }

    [Fact] public async Task Bulk_retry_applies_the_filter_capacity_dependencies_and_leaves_queue_deliveries()
    {
        var parent = new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "x", CreatedUtc = now.AddMinutes(-9), Attempts = 5 };
        var child = new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "x", CreatedUtc = now.AddMinutes(-8) };
        await using (var db = factory.CreateDbContext())
        {
            db.Jobs.AddRange(parent, child, new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "x", CreatedUtc = now.AddMinutes(-7) },
                new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "other" }, new Job { Type = "b", State = JobState.DeadLetter, ErrorCode = "x" },
                new Job { Type = "a", State = JobState.Cancelled, ErrorCode = "x" }, new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "x", IdempotencyKey = "dbqueue:1:2" },
                new Job { Type = "a", State = JobState.DeadLetter, ErrorCode = "x", CreatedUtc = now.AddDays(-3) });
            db.JobDependencies.Add(new JobDependency { JobId = child.Id, DependsOnJobId = parent.Id });
            await db.SaveChangesAsync();
        }
        var filter = new JobFilter(JobState.DeadLetter, "a", "default", "x", new DateTimeOffset(now.AddHours(-1)), new DateTimeOffset(now.AddHours(1)));
        var tight = new BulkRetryService(factory, Options.Create(new RunnerOptions { MaxPendingJobs = 2 }));
        Assert.Equal(new BulkRetryResult(2, 1, 1), await tight.RetryAsync(filter, now, default));
        Assert.Equal(new BulkRetryResult(0, 1, 1), await tight.RetryAsync(filter, now, default));
        await using (var db = factory.CreateDbContext())
        {
            var read = await db.Jobs.SingleAsync(x => x.Id == parent.Id); Assert.Equal((JobState.Pending, 0, (string?)null), (read.State, read.Attempts, read.ErrorCode));
            Assert.Equal(JobState.Blocked, (await db.Jobs.SingleAsync(x => x.Id == child.Id)).State);
            Assert.Equal(5, await db.Jobs.CountAsync(x => x.State == JobState.DeadLetter));
        }
        Assert.Equal(1, (await new BulkRetryService(factory).RetryAsync(filter, now, default)).Processed);
        await Assert.ThrowsAsync<ArgumentException>(() => new BulkRetryService(factory).RetryAsync(new(JobState.Succeeded), now, default));
    }

    [Fact] public async Task Concurrent_bulk_retries_handle_each_job_once()
    {
        await using (var db = factory.CreateDbContext()) { db.Jobs.AddRange(Enumerable.Range(0, 40).Select(_ => new Job { Type = "a", State = JobState.DeadLetter })); await db.SaveChangesAsync(); }
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => new BulkRetryService(factory).RetryAsync(new(JobState.DeadLetter), now, default)));
        Assert.Equal(40, results.Sum(x => x.Processed));
    }
}
