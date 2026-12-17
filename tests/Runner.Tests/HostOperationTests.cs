using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Runner.Contracts;
using Runner.Engine;
using Runner.Engine.Packaging;
using Xunit;
namespace Runner.Tests;

public sealed class HostOperationTests : IAsyncLifetime
{
    private sealed class Echo : IHostOperation
    {
        public string Name => "test.echo";
        public HostCall? Last;
        public Task<string> InvokeAsync(HostCall call, string requestJson, CancellationToken ct) { Last = call; return Task.FromResult(requestJson); }
    }
    private sealed class Factory(DbContextOptions<RunnerDb> options) : IDbContextFactory<RunnerDb> { public RunnerDb CreateDbContext() => new(options); }
    private Factory factory = null!;
    private JobStore store = null!;

    public async Task InitializeAsync()
    {
        factory = new Factory(new DbContextOptionsBuilder<RunnerDb>().UseSqlite($"Data Source={Path.GetTempPath()}runner-host-{Guid.NewGuid():N}.db").Options);
        store = new JobStore(factory);
        await using var db = factory.CreateDbContext(); await db.Database.EnsureCreatedAsync();
    }
    public async Task DisposeAsync() { await using var db = factory.CreateDbContext(); await db.Database.EnsureDeletedAsync(); }

    private async Task<Job> Claimed()
    {
        await using (var db = factory.CreateDbContext()) { db.Add(new Job { Type = "test", AvailableUtc = DateTime.UtcNow.AddSeconds(-1) }); await db.SaveChangesAsync(); }
        return (await store.ClaimAsync("w", DateTime.UtcNow, TimeSpan.FromSeconds(30), default))!;
    }

    [Fact] public async Task Host_call_reaches_registered_operation_in_process()
    {
        var echo = new Echo();
        var job = await Claimed();
        var context = JobContexts.Create(job, store, new HostOperationRegistry([echo]), _ => { });
        Assert.Equal("""{"a":1}""", await context.InvokeHostAsync!("test.echo", """{"a":1}""", default));
        Assert.Equal(job.LeaseToken, echo.Last!.Job.LeaseToken);
        var unknown = await Assert.ThrowsAsync<JobExecutionException>(() => context.InvokeHostAsync!("test.missing", "{}", default));
        Assert.Equal("host_operation_unknown", unknown.Code);
    }

    [Fact] public async Task Host_call_over_limit_fails_with_stable_code()
    {
        var context = JobContexts.Create(await Claimed(), store, new HostOperationRegistry([new Echo()]), _ => { });
        var big = "\"" + new string('x', 1100 * 1024) + "\"";
        var error = await Assert.ThrowsAsync<JobExecutionException>(() => context.InvokeHostAsync!("test.echo", big, default));
        Assert.Equal("host_payload_limit", error.Code);
    }

    [Fact] public async Task Host_call_round_trips_through_process_mode_child()
    {
        var host = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Runner.Host/bin/Release/net11.0/Runner.Host.dll"));
        Assert.True(File.Exists(host), $"Build Runner.Host first: {host}");
        var fixture = Path.Combine(AppContext.BaseDirectory, "package-fixture");
        var executor = new IsolatedExecutor(Options.Create(new ExecutionOptions { ExecutorAssembly = host }), Options.Create(new OperationOptions()));
        var echo = new Echo();
        var job = await Claimed();
        string? result = null;
        var context = JobContexts.Create(job, store, new HostOperationRegistry([echo]), json => result = json) with { Payload = """{"hostOp":"test.echo","request":{"n":7}}""" };
        await executor.ExecuteAsync(context, fixture, new PackageInfo("host.echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow), null, default);
        Assert.Equal("""{"n":7}""", result);
        Assert.Equal(job.LeaseToken, echo.Last!.Job.LeaseToken);

        var failing = JobContexts.Create(job, store, new HostOperationRegistry([echo]), _ => { }) with { Payload = """{"hostOp":"test.missing","request":{}}""" };
        var error = await Assert.ThrowsAsync<JobExecutionException>(() =>
            executor.ExecuteAsync(failing, fixture, new PackageInfo("host.echo", "1.0.0", "Runner.SamplePlugin.dll", "Runner.SamplePlugin.EchoPlugin", "", DateTime.UtcNow), null, default));
        Assert.Equal("host_operation_unknown", error.Code);
    }
}
