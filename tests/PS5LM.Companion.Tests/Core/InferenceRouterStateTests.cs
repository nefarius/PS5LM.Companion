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
    public async Task Lease_keeps_the_observed_peer_across_a_same_name_edit()
    {
        var (router, registry, _, _) = Create("den");
        var options = new PS5Options { Host = "den.lan" };
        Assert.True(registry.Update("den", options).Succeeded);
        Serve(registry, "den");
        var store = registry.Find("den")!.Store;
        store.Publish(store.Current with { LlamaPeerAddress = "192.0.2.1" });
        var lease = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        try
        {
            Assert.True(registry.Update("den", options).Succeeded);
            store.Publish(store.Current with { LlamaPeerAddress = "192.0.2.2" });
            Assert.Equal("192.0.2.1", lease.PeerAddress);
        }
        finally
        {
            lease.Release();
        }
    }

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
        var (router, registry, _, _) = Create("den", "spare");
        registry.Find("spare")!.Store.Publish(CompanionStatus.Initial with { Lifecycle = CompanionLifecycle.Loading });
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var first = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        // A replica becomes available without any lease being released: the arrival must hand it to the queued request first.
        Serve(registry, "spare");
        var second = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        var firstLease = (await first.WaitAsync(TimeSpan.FromSeconds(5))).Lease!;
        Assert.Equal("spare", firstLease.Console.Id);
        Assert.False(second.IsCompleted);
        held.Release();
        var secondLease = (await second.WaitAsync(TimeSpan.FromSeconds(5))).Lease!;
        Assert.Equal("den", secondLease.Console.Id);
        firstLease.Release();
        secondLease.Release();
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

    [Fact]
    public async Task A_queued_self_test_does_not_keep_a_normal_request_from_a_free_replica()
    {
        var (_, registry, pools, time) = Create("den", "spare");
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5, MaxQueuedRequests = 1 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den")).Lease!;
        var selfTest = router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den");
        await Task.Delay(50);
        Assert.False(selfTest.IsCompleted);

        var normal = await router.AcquireAsync("chat", CancellationToken.None);

        Assert.Equal(AdmissionFailure.None, normal.Failure);
        Assert.Equal("spare", normal.Lease!.Console.Id);
        normal.Lease.Release();
        held.Release();
        (await selfTest.WaitAsync(TimeSpan.FromSeconds(5))).Lease!.Release();
    }

    [Fact]
    public async Task A_renamed_console_keeps_its_count_and_a_reused_id_does_not_inherit_it()
    {
        var (router, registry, pools, _) = Create("den");
        var original = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;

        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.8" }, "lounge").Succeeded);
        Serve(registry, "lounge");
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        Serve(registry, "den");
        Assert.True(pools.Update("chat", Model, ["lounge", "den"]).Succeeded);
        var reused = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        Assert.Equal("den", reused.Console.Id);

        reused.Release();

        var replicas = Assert.Single(router.Snapshot()).Replicas.ToDictionary(r => r.ConsoleId, r => r.ActiveRequests);
        Assert.Equal(1, replicas["lounge"]);
        Assert.Equal(0, replicas["den"]);
        original.Release();
        Assert.All(Assert.Single(router.Snapshot()).Replicas, r => Assert.Equal(0, r.ActiveRequests));
    }

    [Fact]
    public async Task A_lease_of_a_removed_console_keeps_its_slot_occupied_for_the_console_that_reuses_its_id()
    {
        var (router, registry, pools, _) = Create("den", "spare");
        var old = (await router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den")).Lease!;

        Assert.True(registry.Remove("den").Succeeded);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        Serve(registry, "den");
        Assert.True(pools.Update("chat", Model, ["den", "spare"]).Succeeded);
        var waiting = router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den");
        await Task.Delay(50);

        // The new console shares the limit with the stream still running on its predecessor.
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);

        old.Release();
        var fresh = (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Lease!;

        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);
        fresh.Release();
        Assert.Equal(0, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);
    }

    [Fact]
    public async Task A_stale_rename_notice_does_not_move_the_requests_of_a_pool_that_took_the_old_alias()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Serve(registry, "den");
        var original = new InferencePool("chat", Model, ["den"], InferencePoolOrigin.User);
        var pools = new FakePools(original);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var first = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        // The pool is renamed, a new pool takes "chat" and a request queues for it, all before the router hears of the rename.
        var renamed = original with { Alias = "talk" };
        var replacement = new InferencePool("chat", Model, ["den"], InferencePoolOrigin.User);
        pools.Set(renamed, replacement);
        var second = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);
        pools.RaiseAliasChanged("chat", "talk");

        held.Release();
        var firstAdmission = await first.WaitAsync(TimeSpan.FromSeconds(5));
        firstAdmission.Lease!.Release();
        var secondAdmission = await second.WaitAsync(TimeSpan.FromSeconds(5));
        secondAdmission.Lease!.Release();

        Assert.Equal("talk", firstAdmission.Pool);
        Assert.Equal("chat", secondAdmission.Pool);
    }

    [Fact]
    public void Removing_a_console_keeps_the_pool_membership_of_a_console_that_already_took_its_id()
    {
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Assert.True(registry.Add("spare", new PS5Options { Host = "10.0.0.7" }).Succeeded);
        var reused = false;
        registry.Changed += change =>
        {
            if (!reused && change.Kind == ConsoleChangeKind.Removed)
            {
                reused = true;
                Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
            }
        };
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("solo", Model, ["den"]).Succeeded);

        Assert.True(registry.Remove("den").Succeeded);

        Assert.True(reused);
        Assert.Equal(["den"], pools.Find("solo")!.Consoles);
    }

    [Fact]
    public async Task A_late_removal_notice_does_not_drop_the_slot_of_a_console_that_took_the_id()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Assert.True(registry.Add("spare", new PS5Options { Host = "10.0.0.7" }).Succeeded);
        Serve(registry, "den");
        Serve(registry, "spare");
        InferenceRouter? router = null;
        Task<InferenceAdmission>? replacement = null;
        var reused = false;

        // Subscribed before the pools and the router: the replacement is admitted before either hears of the removal.
        // The slot is free, so the admission completes inside the handler; the test awaits it afterwards, with a timeout.
        registry.Changed += change =>
        {
            if (!reused && change.Kind == ConsoleChangeKind.Removed)
            {
                reused = true;
                Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
                Serve(registry, "den");
                replacement = router!.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den");
            }
        };
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ["den", "spare"]).Succeeded);
        router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);

        Assert.True(registry.Remove("den").Succeeded);

        Assert.NotNull(replacement);
        var replacementLease = (await replacement.WaitAsync(TimeSpan.FromSeconds(5))).Lease;
        Assert.NotNull(replacementLease);
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);
        replacementLease.Release();
        Assert.Equal(0, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);
    }

    [Fact]
    public async Task A_rename_merges_the_slot_with_one_the_new_console_already_used()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Serve(registry, "den");
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ["den"]).Succeeded);
        InferenceRouter? router = null;
        Task<InferenceAdmission>? destination = null;
        var admitted = false;

        // After the pool followed the rename but before the router heard of it, a request is admitted to the renamed console.
        registry.Changed += change =>
        {
            if (!admitted && change.IsRename)
            {
                admitted = true;
                Serve(registry, "lounge");
                destination = router!.AcquireAsync("chat", CancellationToken.None);
            }
        };
        router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5, MaxConcurrentPerConsole = 2 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;

        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.8" }, "lounge").Succeeded);

        Assert.NotNull(destination);
        var destinationLease = (await destination.WaitAsync(TimeSpan.FromSeconds(5))).Lease;
        Assert.NotNull(destinationLease);
        Assert.Equal(2, Assert.Single(router.Snapshot()).Replicas.Single().ActiveRequests);
        held.Release();
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single().ActiveRequests);
        destinationLease.Release();
        Assert.Equal(0, Assert.Single(router.Snapshot()).Replicas.Single().ActiveRequests);
    }

    [Fact]
    public async Task A_renamed_console_shares_the_limit_of_its_predecessor_before_the_router_hears_of_the_rename()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Serve(registry, "den");
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ["den"]).Succeeded);
        InferenceRouter? router = null;
        Task<InferenceAdmission>? second = null;

        // The renamed console is eligible here, before the router's own notice: at a limit of one the lease on "den" still counts.
        registry.Changed += change =>
        {
            if (second is null && change.IsRename)
            {
                Serve(registry, "lounge");
                second = router!.AcquireAsync("chat", CancellationToken.None);
            }
        };
        router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5, MaxConcurrentPerConsole = 1 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;

        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.8" }, "lounge").Succeeded);

        Assert.NotNull(second);
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single().ActiveRequests);
        held.Release();
        var admitted = (await second.WaitAsync(TimeSpan.FromSeconds(5))).Lease!;
        Assert.Equal("lounge", admitted.Console.Id);
        admitted.Release();
    }

    [Fact]
    public async Task Registry_notifications_arrive_in_commit_order_even_when_edits_race()
    {
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        var seen = new List<string>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        registry.Changed += change =>
        {
            lock (seen)
            {
                seen.Add(change.Current!.Options.Host);
            }

            if (change.Current.Options.Host == "10.0.0.1")
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        };

        var first = Task.Run(() => registry.Update("den", new PS5Options { Host = "10.0.0.1" }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var second = Task.Run(() => registry.Update("den", new PS5Options { Host = "10.0.0.2" }));
        await Task.Delay(100);
        lock (seen)
        {
            Assert.Equal(["10.0.0.1"], seen);
        }

        release.Set();
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.True((await second.WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.Equal(["10.0.0.1", "10.0.0.2"], seen);
    }

    [Fact]
    public async Task A_late_removal_notice_keeps_the_conversations_of_the_console_that_took_the_id()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Serve(registry, "den");
        InferenceRouter? router = null;
        Task<InferenceAdmission>? replacement = null;
        registry.Changed += change =>
        {
            if (replacement is null && change.Kind == ConsoleChangeKind.Removed)
            {
                Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
                Serve(registry, "den");
                replacement = router!.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
            }
        };
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ["den"]).Succeeded);
        router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);

        Assert.True(registry.Remove("den").Succeeded);

        Assert.NotNull(replacement);
        (await replacement.WaitAsync(TimeSpan.FromSeconds(5))).Lease!.Release();
        var next = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        next.Lease!.Release();
        Assert.Equal(AffinityOutcome.Hit, next.Affinity);
    }

    [Fact]
    public async Task A_pool_rename_keeps_the_newer_conversation_entry_recorded_under_the_new_alias()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        foreach (var id in new[] { "den", "spare" })
        {
            Assert.True(registry.Add(id, new PS5Options { Host = "10.0.0.8" }).Succeeded);
            Serve(registry, id);
        }

        var original = new InferencePool("chat", Model, ["den", "spare"], InferencePoolOrigin.User);
        var pools = new FakePools(original);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        var first = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        first.Lease!.Release();
        var older = first.Lease.Console.Id;
        var other = older == "den" ? "spare" : "den";

        // The rename committed; before its notice, the console that served the conversation is busy and the other one takes over.
        pools.Set(original with { Alias = "talk" });
        var busy = (await router.AcquireAsync("talk", CancellationToken.None, onlyConsole: older)).Lease!;
        var newer = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        newer.Lease!.Release();
        Assert.Equal(other, newer.Lease.Console.Id);
        pools.RaiseAliasChanged("chat", "talk");
        busy.Release();

        var next = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        next.Lease!.Release();
        Assert.Equal(AffinityOutcome.Hit, next.Affinity);
        Assert.Equal(other, next.Lease.Console.Id);
    }

    [Fact]
    public async Task A_queued_request_keeps_its_own_pool_while_a_replacement_pool_holds_its_alias()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Assert.True(registry.Add("spare", new PS5Options { Host = "10.0.0.7" }).Succeeded);
        Serve(registry, "den");
        Serve(registry, "spare");
        var original = new InferencePool("chat", Model, ["den"], InferencePoolOrigin.User);
        var pools = new FakePools(original);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var queued = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);

        // The pool is renamed and another one takes "chat" with a free console, before the router hears of the rename.
        pools.Set(original with { Alias = "talk" }, new InferencePool("chat", Model, ["spare"], InferencePoolOrigin.User));
        var arrival = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        await Task.Delay(50);

        Assert.Equal("spare", arrival.Console.Id);
        Assert.False(queued.IsCompleted);
        arrival.Release();
        Assert.False(queued.IsCompleted);
        held.Release();
        var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("den", admitted.Lease!.Console.Id);
        Assert.Equal("talk", admitted.Pool);
        admitted.Lease.Release();
    }

    [Fact]
    public async Task A_stale_rename_notice_leaves_the_conversations_of_the_replacement_pool_under_the_alias()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        foreach (var id in new[] { "den", "spare" })
        {
            Assert.True(registry.Add(id, new PS5Options { Host = "10.0.0.8" }).Succeeded);
            Serve(registry, id);
        }

        var original = new InferencePool("chat", Model, ["den", "spare"], InferencePoolOrigin.User);
        var pools = new FakePools(original);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        pools.Set(original with { Alias = "talk" }, new InferencePool("chat", Model, ["den", "spare"], InferencePoolOrigin.User));
        var first = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        first.Lease!.Release();

        pools.RaiseAliasChanged("chat", "talk");

        var stillThere = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        stillThere.Lease!.Release();
        var moved = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        moved.Lease!.Release();
        Assert.Equal(AffinityOutcome.Hit, stillThere.Affinity);
        Assert.Equal(AffinityOutcome.New, moved.Affinity);
    }
    [Fact]
    public async Task A_conversation_keeps_its_console_across_a_pool_rename_that_precedes_its_notice()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        foreach (var id in new[] { "den", "spare" })
        {
            Assert.True(registry.Add(id, new PS5Options { Host = "10.0.0.8" }).Succeeded);
            Serve(registry, id);
        }

        var original = new InferencePool("chat", Model, ["den", "spare"], InferencePoolOrigin.User);
        var pools = new FakePools(original);
        var router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        var first = await router.AcquireAsync("chat", CancellationToken.None, affinityKey: "session");
        first.Lease!.Release();

        // Both consoles are free; the rename is committed but its notice has not been raised yet.
        pools.Set(original with { Alias = "talk" });
        var next = await router.AcquireAsync("talk", CancellationToken.None, affinityKey: "session");
        next.Lease!.Release();

        Assert.Equal(AffinityOutcome.Hit, next.Affinity);
        Assert.Equal(first.Lease.Console.Id, next.Lease.Console.Id);
    }

    [Fact]
    public async Task A_console_that_reuses_an_id_is_held_to_the_limit_before_the_removal_notice_arrives()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
        var registry = new ConsoleRegistry(new ConsolesOptions(), new FakeConnectorFactory(), time);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Serve(registry, "den");
        InferenceRouter? router = null;
        Task<InferenceAdmission>? replacement = null;
        registry.Changed += change =>
        {
            if (replacement is null && change.Kind == ConsoleChangeKind.Removed)
            {
                Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
                Serve(registry, "den");
                replacement = router!.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den");
            }
        };
        var pools = new HybridInferencePools(new InferenceOptions(), registry);
        Assert.True(pools.Add("chat", Model, ["den"]).Succeeded);
        router = new InferenceRouter(registry, new InferenceOptions { QueueTimeoutSeconds = 5 }, pools, time);
        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;

        Assert.True(registry.Remove("den").Succeeded);

        Assert.NotNull(replacement);
        await Task.Delay(50);
        Assert.False(replacement.IsCompleted);
        held.Release();
        var admitted = (await replacement.WaitAsync(TimeSpan.FromSeconds(5))).Lease;
        Assert.NotNull(admitted);
        Assert.Equal(1, Assert.Single(router.Snapshot()).Replicas.Single(r => r.ConsoleId == "den").ActiveRequests);
        admitted.Release();
    }

    [Fact]
    public async Task A_re_added_console_renamed_before_any_lookup_keeps_the_requests_of_the_removed_one()
    {
        var (router, registry, pools, _) = Create("den", "spare");
        var held = (await router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den")).Lease!;

        Assert.True(registry.Remove("den").Succeeded);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.9" }, "lounge").Succeeded);
        Serve(registry, "lounge");
        Assert.True(pools.Add("solo", Model, ["lounge"]).Succeeded);

        var waiting = router.AcquireAsync("solo", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        held.Release();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Lease!.Release();
    }

    private sealed class FakePools(params InferencePool[] pools) : IInferencePoolSource
    {
        private IReadOnlyList<InferencePool> _pools = pools;

        public IReadOnlyList<InferencePool> All => _pools;

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<string, string>? AliasChanged;

        public void Set(params InferencePool[] pools) => _pools = pools;

        public void RaiseAliasChanged(string from, string to) => AliasChanged?.Invoke(from, to);

        public InferencePool? Find(string? alias) => _pools.FirstOrDefault(p => string.Equals(p.Alias, alias, StringComparison.OrdinalIgnoreCase));

        public InferencePool? Resolve(string? model) => Find(model);

        public PoolEditResult Add(string alias, string model, IReadOnlyList<string> consoles, IReadOnlyList<string>? alternateNames = null) => throw new NotSupportedException();

        public PoolEditResult Update(string alias, string model, IReadOnlyList<string> consoles, string? newAlias = null, IReadOnlyList<string>? alternateNames = null) => throw new NotSupportedException();

        public PoolEditResult Remove(string alias) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_console_added_again_under_the_same_id_inherits_the_requests_still_streaming()
    {
        var (router, registry, pools, _) = Create("den", "spare");
        var held = (await router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den")).Lease!;

        Assert.True(registry.Remove("den").Succeeded);
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        Serve(registry, "den");
        Assert.True(pools.Add("solo", Model, ["den"]).Succeeded);

        Assert.Equal(1, router.Snapshot().Single(p => p.Alias == "solo").Replicas.Single().ActiveRequests);
        held.Release();
        Assert.Equal(0, router.Snapshot().Single(p => p.Alias == "solo").Replicas.Single().ActiveRequests);
    }

    [Fact]
    public async Task A_drained_removal_leaves_nothing_for_a_later_console_with_the_same_id()
    {
        var (router, registry, pools, _) = Create("den", "spare");
        var held = (await router.AcquireAsync("chat", CancellationToken.None, onlyConsole: "den")).Lease!;
        Assert.True(registry.Remove("den").Succeeded);
        held.Release();

        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        Serve(registry, "den");
        Assert.True(pools.Add("solo", Model, ["den"]).Succeeded);

        Assert.Equal(0, router.Snapshot().Single(p => p.Alias == "solo").Replicas.Single().ActiveRequests);
    }
}
