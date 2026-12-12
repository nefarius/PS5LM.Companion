using Microsoft.Extensions.Time.Testing;

using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class InferenceRouterStateTests
{
    private const string Model = "qwen.gguf";

    private static (InferenceRouter Router, ConsoleRegistry Registry, HybridInferencePools Pools, FakeTimeProvider Time) Create(params string[] ids)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        foreach (var id in ids)
        {
            Assert.True(registry.Add(id, new PS5Options { Host = "10.0.0.8" }).Succeeded);
            Serve(registry, id);
        }

        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ids).Succeeded);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        return (router, registry, pools, time);
    }

    private static void Serve(ConsoleRegistry registry, string id) =>
        registry.Find(id)!.Store.Publish(CompanionStatus.Initial with { Lifecycle = CompanionLifecycle.Ready, LoadedModel = "/data/PS5LM/models/qwen.gguf" });

    [Fact]
    public async Task A_lease_held_over_a_rename_still_frees_its_slot()
    {
        var (router, registry, _, _) = Create("den");
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;

        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.8" }, "lounge").Succeeded);
        Serve(registry, "lounge");
        var waiting = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        held.Release();

        var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("lounge", admitted.Lease!.Console.Id);
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single().ActiveRequests);
    }

    [Fact]
    public async Task Removing_a_console_fails_the_requests_waiting_for_it()
    {
        var (router, registry, _, _) = Create("den", "spare");
        registry.Find("spare")!.Store.Publish(CompanionStatus.Initial with { Lifecycle = CompanionLifecycle.Loading });
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var waiting = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        Assert.True(registry.Remove("den").Succeeded);

        Assert.Equal(AdmissionFailure.NoReplica, (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        held.Release();
    }

    [Fact]
    public async Task A_new_arrival_does_not_jump_ahead_of_a_queued_request()
    {
        var (router, _, _, _) = Create("den");
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var first = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);
        var second = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        held.Release();

        var firstLease = (await first.WaitAsync(TimeSpan.FromSeconds(5))).Lease!;
        Assert.False(second.IsCompleted);
        firstLease.Release();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Lease!.Release();
    }

    [Fact]
    public async Task The_queue_timeout_follows_the_time_provider()
    {
        var (router, _, _, time) = Create("den");
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var waiting = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        time.Advance(TimeSpan.FromSeconds(6));

        Assert.Equal(AdmissionFailure.Timeout, (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        held.Release();
    }

    [Fact]
    public async Task Renaming_a_pool_keeps_the_conversation_and_deleting_it_forgets_it()
    {
        var (router, _, pools, _) = Create("den", "other");
        var first = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        first.Lease!.Release();
        var home = first.Lease.Console.Id;

        Assert.True(pools.Update("chat", Model, ["den", "other"], "talk").Succeeded);
        var renamed = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        renamed.Lease!.Release();

        Assert.Equal(AffinityOutcome.Hit, renamed.Affinity);
        Assert.Equal(home, renamed.Lease.Console.Id);

        Assert.True(pools.Remove("talk").Succeeded);
        Assert.True(pools.Add("talk", Model, ["den", "other"]).Succeeded);
        var again = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        again.Lease!.Release();

        Assert.Equal(AffinityOutcome.New, again.Affinity);
    }
}
