using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models.Planning;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class HubFitServiceTests
{
    [Fact]
    public async Task A_file_larger_than_the_budget_is_too_big_without_a_header_request()
    {
        var hub = new HeaderHub();
        var service = new HubFitService(hub);
        var files = new[] { new HubFile("huge.gguf", 20L << 30, "abc") };

        var fits = await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)));

        Assert.Equal(HubFitKind.TooBig, fits.Single().Kind);
        Assert.Equal("too big: the weights alone need more than is free", fits.Single().Detail);
        Assert.Equal(0, hub.Headers);
    }

    [Fact]
    public async Task Files_that_differ_only_in_case_keep_their_own_weight()
    {
        var hub = new HeaderHub();
        var service = new HubFitService(hub);
        var files = new[] { new HubFile("Big.gguf", 20L << 30, "one"), new HubFile("big.gguf", 1L << 30, "two") };

        var fits = await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)));

        Assert.Equal(HubFitKind.TooBig, fits.Single(f => f.Name == "Big.gguf").Kind);
        Assert.NotEqual(HubFitKind.TooBig, fits.Single(f => f.Name == "big.gguf").Kind);
    }

    [Fact]
    public async Task A_split_model_is_judged_from_the_sum_of_its_parts()
    {
        var hub = new HeaderHub();
        var service = new HubFitService(hub);
        var files = new[]
        {
            new HubFile("model-00001-of-00003.gguf", 4L << 30, "a"),
            new HubFile("model-00002-of-00003.gguf", 4L << 30, "b"),
            new HubFile("model-00003-of-00003.gguf", 4L << 30, "c"),
        };

        var fits = await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)));

        Assert.Equal(HubFitKind.TooBig, fits.Single(fit => fit.Name.Contains("00001", StringComparison.Ordinal)).Kind);
        Assert.All(fits.Where(fit => !fit.Name.Contains("00001", StringComparison.Ordinal)), fit => Assert.Equal(HubFitKind.NotApplicable, fit.Kind));
        Assert.Equal(0, hub.Headers);
    }

    [Fact]
    public async Task A_split_model_with_a_missing_part_is_unknown_unless_the_listed_parts_are_already_too_big()
    {
        var hub = new HeaderHub();
        var service = new HubFitService(hub);
        var missing = new[]
        {
            new HubFile("model-00001-of-00003.gguf", 1L << 30, "a"),
            new HubFile("model-00003-of-00003.gguf", 1L << 30, "c"),
        };

        var fits = await Collect(service.CheckAsync("acme/m", missing, ModelBudget.Assumed(11.38)));

        var first = fits.Single(fit => fit.Name == "model-00001-of-00003.gguf");
        Assert.Equal(HubFitKind.Unknown, first.Kind);
        Assert.Equal("not all parts of this split model are listed", first.Detail);
        Assert.Equal(HubFitKind.NotApplicable, fits.Single(fit => fit.Name == "model-00003-of-00003.gguf").Kind);
        Assert.Equal(0, hub.Headers);

        var heavy = new[]
        {
            new HubFile("model-00001-of-00003.gguf", 8L << 30, "a"),
            new HubFile("model-00002-of-00003.gguf", 8L << 30, "b"),
        };
        var heavyFits = await Collect(service.CheckAsync("acme/m", heavy, ModelBudget.Assumed(11.38)));
        var heavyFirst = heavyFits.Single(fit => fit.Name == "model-00001-of-00003.gguf");
        Assert.Equal(HubFitKind.TooBig, heavyFirst.Kind);
        Assert.Equal("too big: the weights alone need more than is free", heavyFirst.Detail);

        var streaming = await Collect(service.CheckAsync("acme/m", heavy, ModelBudget.Assumed(11.38, allowMoeStream: true)));
        Assert.Equal(HubFitKind.Unknown, streaming.Single(fit => fit.Name == heavy[0].Name).Kind);
        Assert.Equal(HubFitKind.NotApplicable, streaming.Single(fit => fit.Name == heavy[1].Name).Kind);
        Assert.Equal(0, hub.Headers);
    }

    [Theory]
    [InlineData("llama", 64u, HubFitKind.Fits)]
    [InlineData("qwen4exp", 64u, HubFitKind.Fits)]
    [InlineData("llama", 0u, HubFitKind.TooBig)]
    public async Task Only_a_streaming_console_checks_oversized_headers(string architecture, uint experts, HubFitKind expected)
    {
        var hub = new HeaderHub { Header = ChatHeader(architecture, experts) };
        var service = new HubFitService(hub);
        HubFile[] files = [new("big.gguf", 20L << 30, "abc")];
        var fs = new FakeFileSystem();
        var root = new StorageRoot("Internal storage", "/data/PS5LM", "/data/PS5LM", Writable: true);
        Assert.True(AppVersion.TryParseContentVersion("01.012.000", out var v012));
        var installations = new[]
        {
            new Installation(VariantProfile.PS5LM, root, null) { AppVersion = v012 },
            new Installation(VariantProfile.PS5LMPlus, root, null) { AppVersion = AppVersion.MoeStream },
            new Installation(VariantProfile.PS5LM, root, null),
        };

        foreach (var installation in installations)
        {
            var budget = await service.ReadBudgetAsync(fs, installation, CancellationToken.None);
            Assert.False(budget.AllowMoeStream);
            var fit = (await Collect(service.CheckAsync("acme/m", files, budget))).Single();
            Assert.Equal(HubFitKind.TooBig, fit.Kind);
        }

        Assert.Equal(0, hub.Headers);
        fs.Unreachable = true;
        var current = await service.ReadBudgetAsync(
            fs, new Installation(VariantProfile.PS5LM, root, null) { AppVersion = AppVersion.MoeStream }, CancellationToken.None);
        Assert.True(current.AllowMoeStream);
        Assert.False(current.FromAppLog);
        var result = (await Collect(service.CheckAsync("acme/m", files, current))).Single();
        Assert.Equal(expected, result.Kind);
        Assert.Equal(1, hub.Headers);
        if (expected == HubFitKind.Fits)
        {
            Assert.Contains("MoE stream", result.Label, StringComparison.Ordinal);
            Assert.Contains("MiB MoE stream", result.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_complete_split_can_stream_based_on_the_sum_of_its_parts()
    {
        var hub = new HeaderHub { Header = ChatHeader("qwen4exp", 64) };
        var service = new HubFitService(hub);
        HubFile[] files = [new("model-00001-of-00002.gguf", 8L << 30, "a"), new("model-00002-of-00002.gguf", 8L << 30, "b")];

        var fits = await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38, allowMoeStream: true)));

        Assert.Contains("MoE stream", fits.Single(fit => fit.Name == files[0].Name).Label, StringComparison.Ordinal);
        Assert.Equal(HubFitKind.NotApplicable, fits.Single(fit => fit.Name == files[1].Name).Kind);
        Assert.Equal(1, hub.Headers);
    }

    [Fact]
    public async Task Two_header_checks_run_at_a_time_and_a_repeat_uses_the_hash()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new HeaderHub { Hold = gate.Task };
        var service = new HubFitService(hub);
        var header = new GgufBuilder()
            .Kv("general.architecture", "llama")
            .Kv("llama.block_count", 4u)
            .Kv("llama.attention.head_count", 4u)
            .Kv("llama.embedding_length", 128u)
            .Kv("llama.context_length", 8192u)
            .Bytes();
        hub.Header = header;
        var files = new[]
        {
            new HubFile("a.gguf", 1024, "one"),
            new HubFile("b.gguf", 1024, "two"),
            new HubFile("c.gguf", 1024, "three"),
        };

        var running = Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)));
        await hub.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HubFitService.MaxConcurrent, hub.InFlight);
        gate.SetResult();
        var fits = await running;

        Assert.Equal(3, hub.Headers);
        Assert.All(fits, fit => Assert.Equal(HubFitKind.Fits, fit.Kind));

        hub.Headers = 0;
        var again = await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)));
        Assert.Equal(0, hub.Headers);
        Assert.Equal(fits.Select(fit => fit.Kind), again.Select(fit => fit.Kind));
    }

    [Fact]
    public async Task The_same_hash_under_another_name_is_planned_for_that_name()
    {
        var header = new GgufBuilder()
            .Kv("general.architecture", "llama")
            .Kv("general.name", "Llama")
            .Kv("llama.block_count", 4u)
            .Kv("llama.attention.head_count", 4u)
            .Kv("llama.embedding_length", 128u)
            .Bytes();
        var hub = new HeaderHub { Header = header };
        var service = new HubFitService(hub);
        var budget = ModelBudget.Assumed(11.38);

        var plain = await Collect(service.CheckAsync("acme/m", [new HubFile("plain.gguf", 1024, "same")], budget));
        var named = await Collect(service.CheckAsync("acme/m", [new HubFile("gpt-oss-copy.gguf", 1024, "same")], budget));
        var again = await Collect(service.CheckAsync("acme/m", [new HubFile("plain.gguf", 1024, "same")], budget));

        Assert.Equal(2, hub.Headers);
        Assert.Equal("Fits - 64k, q8_0", plain.Single().Label);
        Assert.Equal("Fits - 16k, q8_0", named.Single().Label);
        Assert.Equal(plain.Single().Label, again.Single().Label);
    }

    [Fact]
    public async Task A_hub_that_refuses_the_header_is_unknown_and_not_remembered()
    {
        var hub = new HeaderHub { Fail = true };
        var service = new HubFitService(hub);
        var files = new[] { new HubFile("a.gguf", 1024, "abc") };

        var first = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)))).Single();
        var second = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)))).Single();

        Assert.Equal(HubFitKind.Unknown, first.Kind);
        Assert.Equal(HubFitKind.Unknown, second.Kind);
        Assert.Equal(2, hub.Headers);
    }

    [Fact]
    public async Task A_truncated_header_is_unknown_and_not_remembered()
    {
        var full = new GgufBuilder()
            .Kv("general.architecture", "llama")
            .Kv("llama.block_count", 4u)
            .Kv("llama.attention.head_count", 4u)
            .Kv("llama.embedding_length", 128u)
            .Bytes();
        var hub = new HeaderHub { Header = full[..(full.Length - 5)] };
        var service = new HubFitService(hub);
        var files = new[] { new HubFile("a.gguf", 1024, "abc") };

        var first = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)))).Single();
        hub.Header = full;
        var second = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(11.38)))).Single();

        Assert.Equal(HubFitKind.Unknown, first.Kind);
        Assert.Equal(HubFitKind.Fits, second.Kind);
        Assert.Equal(2, hub.Headers);
    }

    [Fact]
    public async Task The_budget_is_read_from_the_state_root_and_falls_back_when_it_cannot()
    {
        var fs = new FakeFileSystem()
            .AddFile("/data/PS5LM/app.log", "device 1 Vulkan0 (GPU): 9.25 / 14.00 GiB free")
            .AddFile("/data/PS5LM/settings.json", """{"ctx_cap":32768}""");
        var service = new HubFitService(new HeaderHub(), defaultBudgetGib: 11.38);
        var root = new StorageRoot("Internal storage", "/data/PS5LM", "/data/PS5LM", Writable: true);

        var budget = await service.ReadBudgetAsync(fs, root, CancellationToken.None);
        Assert.True(budget.FromAppLog);
        Assert.Equal(9.25, budget.Gib);
        Assert.Equal(32768u, budget.CtxCap);

        fs.Unreachable = true;
        var assumed = await service.ReadBudgetAsync(fs, root, CancellationToken.None);
        Assert.False(assumed.FromAppLog);
        Assert.Equal("assumed 11.4 GiB", assumed.Caption);

        var missing = await service.ReadBudgetAsync(fs, (StorageRoot?)null, CancellationToken.None);
        Assert.False(missing.FromAppLog);
    }

    [Fact]
    public async Task The_budget_allows_asymmetric_kv_only_for_PS5LM_0_12()
    {
        Assert.True(AppVersion.TryParseContentVersion("01.012.000", out var v012));
        Assert.True(AppVersion.TryParseContentVersion("01.011.000", out var v011));
        var fs = new FakeFileSystem()
            .AddFile("/data/PS5LM/app.log", "device 1 Vulkan0 (GPU): 9.25 / 14.00 GiB free")
            .AddFile("/data/PS5LM/settings.json", """{"kv_type":"q8_0/q4_0"}""");
        var service = new HubFitService(new HeaderHub(), defaultBudgetGib: 11.38);
        var root = new StorageRoot("Internal storage", "/data/PS5LM", "/data/PS5LM", Writable: true);

        var current = await service.ReadBudgetAsync(
            fs,
            new Installation(VariantProfile.PS5LM, root, null) { AppVersion = v012 },
            CancellationToken.None);
        var older = await service.ReadBudgetAsync(
            fs,
            new Installation(VariantProfile.PS5LM, root, null) { AppVersion = v011 },
            CancellationToken.None);
        var unknown = await service.ReadBudgetAsync(
            fs,
            new Installation(VariantProfile.PS5LM, root, null),
            CancellationToken.None);
        var plus = await service.ReadBudgetAsync(
            fs,
            new Installation(VariantProfile.PS5LMPlus, root, null) { AppVersion = v012 },
            CancellationToken.None);

        Assert.True(current.AllowAsymmetricKv);
        Assert.Equal("q8_0/q4_0", current.KvType);
        Assert.False(older.AllowAsymmetricKv);
        Assert.Equal("q8_0/q4_0", older.KvType);
        Assert.False(unknown.AllowAsymmetricKv);
        Assert.Equal("q8_0/q4_0", unknown.KvType);
        Assert.False(plus.AllowAsymmetricKv);
    }

    [Fact]
    public async Task Asymmetric_kv_permission_is_part_of_the_fit_cache_key()
    {
        var header = new GgufBuilder()
            .Kv("general.architecture", "llama")
            .Kv("general.name", "Dense")
            .Kv("llama.block_count", 32u)
            .Kv("llama.attention.head_count", 8u)
            .Kv("llama.attention.head_count_kv", 8u)
            .Kv("llama.embedding_length", 1024u)
            .Kv("llama.attention.key_length", 128u)
            .Kv("llama.attention.value_length", 128u)
            .Kv("llama.context_length", 65536u)
            .Bytes();
        var hub = new HeaderHub { Header = header };
        var service = new HubFitService(hub);
        var files = new[] { new HubFile("dense.gguf", 1L << 30, "abc") };

        var older = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(5.5)))).Single();
        var current = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(5.5, allowAsymmetricKv: true)))).Single();
        var again = (await Collect(service.CheckAsync("acme/m", files, ModelBudget.Assumed(5.5, allowAsymmetricKv: true)))).Single();

        Assert.Equal(2, hub.Headers);
        Assert.Equal("Fits - 64k, q4_0", older.Label);
        Assert.Equal("Fits - 64k, q8_0/q4_0", current.Label);
        Assert.Equal(current.Label, again.Label);
    }

    [Fact]
    public async Task Streaming_permission_is_part_of_the_fit_cache_key_even_when_both_plans_read_the_header()
    {
        var hub = new HeaderHub { Header = ChatHeader("llama", 0) };
        var service = new HubFitService(hub);
        var budget = ModelBudget.Assumed(11.38);
        HubFile[] files = [new("small.gguf", 1L << 30, "abc")];

        var older = (await Collect(service.CheckAsync("acme/m", files, budget))).Single();
        var current = (await Collect(service.CheckAsync("acme/m", files, budget with { AllowMoeStream = true }))).Single();
        var again = (await Collect(service.CheckAsync("acme/m", files, budget with { AllowMoeStream = true }))).Single();

        Assert.Equal(HubFitKind.Fits, older.Kind);
        Assert.Equal(older, current);
        Assert.Equal(current, again);
        Assert.Equal(2, hub.Headers);
    }

    private static byte[] ChatHeader(string architecture, uint experts) => new GgufBuilder()
        .Kv("general.architecture", architecture)
        .Kv($"{architecture}.block_count", 4u)
        .Kv($"{architecture}.attention.head_count", 4u)
        .Kv($"{architecture}.embedding_length", 128u)
        .Kv($"{architecture}.context_length", 8192u)
        .Kv($"{architecture}.expert_count", experts)
        .Bytes();

    private static async Task<List<HubFileFit>> Collect(IAsyncEnumerable<HubFileFit> fits)
    {
        var list = new List<HubFileFit>();
        await foreach (var fit in fits)
        {
            list.Add(fit);
        }

        return list;
    }

    private sealed class HeaderHub : IModelHub
    {
        private int _inFlight;

        public byte[] Header { get; set; } = [];

        public bool Fail { get; set; }

        public int Headers { get; set; }

        public int InFlight => _inFlight;

        public Task Hold { get; set; } = Task.CompletedTask;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<HubRepo>> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HubRepo>>([]);

        public Task<IReadOnlyList<HubFile>> ListFilesAsync(string repo, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<HubFile>>([]);

        public async Task<Stream> OpenHeaderAsync(string repo, string fileName, CancellationToken cancellationToken)
        {
            Headers++;
            var now = Interlocked.Increment(ref _inFlight);
            if (now == HubFitService.MaxConcurrent)
            {
                Entered.TrySetResult();
            }

            try
            {
                await Hold.WaitAsync(cancellationToken);
                if (Fail)
                {
                    throw new HubUnavailableException("no");
                }

                return new MemoryStream(Header, writable: false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public Task DownloadAsync(string repo, string fileName, string destinationPath, IProgress<long>? progress, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
