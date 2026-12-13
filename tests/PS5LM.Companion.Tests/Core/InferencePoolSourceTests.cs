using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class InferencePoolSourceTests
{
    [Fact]
    public void Configuration_pools_stay_read_only_and_win_over_a_stored_alias()
    {
        var warnings = new List<string>();
        var store = new MemoryPoolStore
        {
            Pools =
            [
                new StoredInferencePool("chat", "other.gguf", ["a"]),
                new StoredInferencePool("extra", "qwen.gguf", ["a"]),
            ],
        };
        var pools = Source(store, warnings, configured: true);

        Assert.Equal(InferencePoolOrigin.Configuration, pools.Find("chat")!.Origin);
        Assert.Equal("qwen.gguf", pools.Find("chat")!.Model);
        Assert.Equal(PoolEditStatus.ReadOnly, pools.Update("chat", "x.gguf", ["a"]).Status);
        Assert.Equal(PoolEditStatus.ReadOnly, pools.Remove("chat").Status);
        Assert.Equal(InferencePoolOrigin.User, pools.Find("extra")!.Origin);
        Assert.Contains("chat", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Renaming_a_user_pool_moves_it_and_persists()
    {
        var store = new MemoryPoolStore { Pools = [new StoredInferencePool("old", "qwen.gguf", ["a"])] };
        var pools = Source(store, [], configured: false);

        var result = pools.Update("old", "qwen.gguf", ["a"], "New-Name");

        Assert.True(result.Succeeded);
        Assert.Null(pools.Find("old"));
        Assert.Equal("new-name", pools.Find("new-name")!.Alias);
        Assert.Equal("new-name", Assert.Single(store.Pools).Alias);
    }

    [Fact]
    public void Renaming_onto_an_existing_alias_is_a_conflict()
    {
        var store = new MemoryPoolStore
        {
            Pools = [new StoredInferencePool("one", "a.gguf", ["a"]), new StoredInferencePool("two", "b.gguf", ["a"])],
        };
        var pools = Source(store, [], configured: true);

        Assert.Equal(PoolEditStatus.Conflict, pools.Update("one", "a.gguf", ["a"], "two").Status);
        Assert.Equal(PoolEditStatus.Conflict, pools.Update("one", "a.gguf", ["a"], "chat").Status);
        Assert.Equal(PoolEditStatus.Invalid, pools.Update("one", "a.gguf", ["a"], " ").Status);
        Assert.NotNull(pools.Find("one"));
    }

    [Fact]
    public void A_missing_alias_or_console_is_rejected()
    {
        var pools = Source(new MemoryPoolStore(), [], configured: false);

        Assert.Equal(PoolEditStatus.Invalid, pools.Add(null!, "qwen.gguf", ["a"]).Status);
        Assert.Equal(PoolEditStatus.Invalid, pools.Add("chat", "qwen.gguf", [null!]).Status);
        Assert.Null(pools.Find("chat"));
    }

    [Fact]
    public void A_stored_pool_hidden_by_configuration_survives_another_edit()
    {
        var store = new MemoryPoolStore
        {
            Pools =
            [
                new StoredInferencePool("chat", "other.gguf", ["a"]),
                new StoredInferencePool("extra", "qwen.gguf", ["a"]),
            ],
        };
        var pools = Source(store, [], configured: true);

        Assert.True(pools.Remove("extra").Succeeded);

        var hidden = Assert.Single(store.Pools);
        Assert.Equal("chat", hidden.Alias);
        Assert.Equal("other.gguf", hidden.Model);
    }

    [Fact]
    public async Task Removing_a_pool_fails_its_waiters_and_a_granted_lease_still_releases()
    {
        var registry = Registry();
        registry.Find("a")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            LoadedModel = "/data/PS5LM/models/qwen.gguf",
        });
        var options = new InferenceOptions { MaxConcurrentPerConsole = 1, QueueTimeoutSeconds = 5 };
        var pools = new HybridInferencePools(options, registry, new MemoryPoolStore());
        Assert.True(pools.Add("chat", "qwen.gguf", ["a"]).Succeeded);
        var router = new InferenceRouter(registry, options, pools);

        var held = (await router.AcquireAsync("chat", CancellationToken.None)).Lease!;
        var waiting = router.AcquireAsync("chat", CancellationToken.None);
        await Task.Delay(50);
        Assert.True(pools.Remove("chat").Succeeded);

        Assert.Equal(AdmissionFailure.UnknownModel, (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Failure);
        held.Release();
        Assert.Equal(AdmissionFailure.UnknownModel, (await router.AcquireAsync("chat", CancellationToken.None)).Failure);
    }

    private static HybridInferencePools Source(MemoryPoolStore store, List<string> warnings, bool configured)
    {
        var options = new InferenceOptions();
        if (configured)
        {
            options.Pools["chat"] = new InferencePoolOptions { Model = "qwen.gguf", Consoles = ["a"] };
        }

        return new HybridInferencePools(options, Registry(), store, warnings.Add);
    }

    [Fact]
    public void Alternate_names_resolve_conflict_and_survive_an_update_without_names()
    {
        var store = new MemoryPoolStore();
        var pools = Source(store, [], configured: true);

        Assert.True(pools.Add("extra", "b.gguf", ["a"], ["claude-*"]).Succeeded);
        Assert.Equal("extra", pools.Resolve("claude-sonnet")!.Alias);
        Assert.Equal("chat", pools.Resolve("chat")!.Alias);
        Assert.Null(pools.Find("claude-sonnet"));
        Assert.Equal(PoolEditStatus.Conflict, pools.Add("other", "c.gguf", ["a"], ["claude-*"]).Status);
        Assert.Equal(PoolEditStatus.Conflict, pools.Add("other", "c.gguf", ["a"], ["chat"]).Status);

        Assert.True(pools.Update("extra", "b2.gguf", ["a"]).Succeeded);
        Assert.Equal(["claude-*"], pools.Find("extra")!.Names);
        Assert.Equal(["claude-*"], Assert.Single(store.Pools).AlternateNames);
        Assert.True(pools.Update("extra", "b2.gguf", ["a"], alternateNames: []).Succeeded);
        Assert.Empty(pools.Find("extra")!.Names);
    }

    [Fact]
    public void Renaming_onto_a_kept_alternate_name_is_rejected()
    {
        var store = new MemoryPoolStore();
        var pools = Source(store, [], configured: false);
        Assert.True(pools.Add("extra", "b.gguf", ["a"], ["new-name", "other"]).Succeeded);

        var result = pools.Update("extra", "b.gguf", ["a"], "New-Name");

        Assert.Equal(PoolEditStatus.Invalid, result.Status);
        Assert.Contains("new-name", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("extra", pools.Find("extra")!.Alias);
        Assert.Equal(["new-name", "other"], pools.Find("extra")!.Names);
        Assert.Equal("extra", Assert.Single(store.Pools).Alias);
    }

    [Fact]
    public void Renaming_a_console_rewrites_user_pools_and_hidden_ones()
    {
        var registry = Registry();
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        var store = new MemoryPoolStore
        {
            Pools = [new StoredInferencePool("chat", "other.gguf", ["den"])],
        };
        var options = new InferenceOptions();
        options.Pools["chat"] = new InferencePoolOptions { Model = "qwen.gguf", Consoles = ["a"] };
        var pools = new HybridInferencePools(options, registry, store, _ => { });
        Assert.True(pools.Add("extra", "b.gguf", ["den", "a"]).Succeeded);

        Assert.True(registry.Update("den", new PS5Options { Host = "10.0.0.9" }, "living-room").Succeeded);

        Assert.Equal(["living-room", "a"], pools.Find("extra")!.Consoles);
        Assert.Equal(["a"], pools.Find("chat")!.Consoles);
        Assert.Equal(["living-room"], store.Pools.Single(pool => pool.Alias == "chat").Consoles);
        Assert.Equal(["living-room", "a"], store.Pools.Single(pool => pool.Alias == "extra").Consoles);
    }

    [Fact]
    public void A_failed_pool_save_during_a_rename_keeps_the_new_id_and_warns()
    {
        var registry = Registry();
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        var warnings = new List<string>();
        var store = new MemoryPoolStore();
        var pools = new HybridInferencePools(new InferenceOptions(), registry, store, warnings.Add);
        Assert.True(pools.Add("extra", "b.gguf", ["den"]).Succeeded);
        var followed = false;
        registry.Changed += _ => followed = true;
        store.FailNextSave = true;

        var renamed = registry.Update("den", new PS5Options { Host = "10.0.0.8" }, "living-room");

        Assert.True(renamed.Succeeded);
        Assert.True(followed);
        Assert.Equal(["living-room"], pools.Find("extra")!.Consoles);
        Assert.Equal(["den"], Assert.Single(store.Pools).Consoles);
        Assert.Contains("living-room", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_stored_pool_whose_names_clash_with_configuration_is_hidden()
    {
        var warnings = new List<string>();
        var store = new MemoryPoolStore { Pools = [new StoredInferencePool("extra", "b.gguf", ["a"], ["chat"])] };
        var pools = Source(store, warnings, configured: true);

        Assert.Null(pools.Find("extra"));
        Assert.Single(warnings);
    }

    [Fact]
    public void Removing_a_console_leaves_the_stored_pools_and_drops_a_pool_without_consoles()
    {
        var registry = Registry();
        Assert.True(registry.Add("den", new PS5Options { Host = "10.0.0.8" }).Succeeded);
        Assert.True(registry.Add("solo", new PS5Options { Host = "10.0.0.9" }).Succeeded);
        var store = new MemoryPoolStore();
        var pools = new HybridInferencePools(new InferenceOptions(), registry, store, _ => { });
        Assert.True(pools.Add("shared", "b.gguf", ["den", "a"]).Succeeded);
        Assert.True(pools.Add("alone", "b.gguf", ["solo"]).Succeeded);

        Assert.True(registry.Remove("den").Succeeded);
        Assert.True(registry.Remove("solo").Succeeded);

        Assert.Equal(["a"], pools.Find("shared")!.Consoles);
        Assert.Null(pools.Find("alone"));
        Assert.Equal(["a"], Assert.Single(store.Pools).Consoles);
    }

    [Fact]
    public void An_edit_returns_the_pool_it_stored()
    {
        var pools = Source(new MemoryPoolStore(), [], configured: false);

        var result = pools.Add("extra", "b.gguf", ["a"]);

        Assert.Equal("b.gguf", result.Pool!.Model);
    }

    [Fact]
    public async Task Rename_notifications_arrive_in_the_order_the_renames_were_committed()
    {
        var pools = Source(new MemoryPoolStore(), [], configured: false);
        Assert.True(pools.Add("chat", "b.gguf", ["a"]).Succeeded);
        Assert.True(pools.Add("other", "c.gguf", ["a"]).Succeeded);
        var seen = new List<(string From, string To)>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        pools.AliasChanged += (from, to) =>
        {
            lock (seen)
            {
                seen.Add((from, to));
            }

            if (from == "chat")
            {
                // The first subscriber is slow: the second rename must not overtake its notification.
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        var first = Task.Run(() => pools.Update("chat", "b.gguf", ["a"], "middle"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = Task.Run(() => pools.Update("other", "c.gguf", ["a"], "chat"));
        await Task.Delay(200);

        lock (seen)
        {
            Assert.Equal([("chat", "middle")], seen);
        }

        release.Set();
        Assert.True((await first).Succeeded);
        Assert.True((await second).Succeeded);
        Assert.Equal([("chat", "middle"), ("other", "chat")], seen);
    }

    [Fact]
    public void A_null_alternate_name_is_ignored_and_the_longest_name_is_accepted()
    {
        Assert.Equal(["x"], InferencePoolRules.NormalizeNames(["x", null!]));
        var longest = new string('a', 100);
        var tooLong = new string('a', 101);

        Assert.Empty(InferencePoolRules.Errors("chat", "m.gguf", ["a"], _ => true, [longest, longest + "*"]));
        Assert.NotEmpty(InferencePoolRules.Errors("chat", "m.gguf", ["a"], _ => true, [tooLong]));
        Assert.Null(new InferencePoolNames([("chat", (IReadOnlyList<string>)[null!, "x"])]).Resolve("nothing"));
    }

    private static ConsoleRegistry Registry()
    {
        var consoles = new ConsolesOptions();
        consoles.Consoles["a"] = new PS5Options { Host = "127.0.0.1" };
        return new ConsoleRegistry(consoles, new FakeConnectorFactory(), TimeProvider.System);
    }

    private sealed class MemoryPoolStore : IInferencePoolStore
    {
        public List<StoredInferencePool> Pools { get; set; } = [];

        public bool FailNextSave { get; set; }

        public IReadOnlyList<StoredInferencePool> Load() => Pools.ToList();

        public void Save(IReadOnlyList<StoredInferencePool> pools)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("No space left on device.");
            }

            Pools = pools.ToList();
        }
    }
}
