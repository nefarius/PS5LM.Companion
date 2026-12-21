using System.Text.Json.Nodes;

using Bunit;

using Microsoft.AspNetCore.Components.Web;

using Microsoft.Extensions.DependencyInjection;

using MudBlazor;
using MudBlazor.Services;

using PS5LM.Companion.App.Components.Pages;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.App;

public sealed class ModelsPageTests
{
    [Fact]
    public async Task The_models_page_turns_auto_load_on_for_the_chosen_model()
    {
        var fs = ConsoleFixtures.PS5LMInstalled()
            .AddFile("/data/PS5LM/models/a.gguf", new byte[1])
            .AddFile(
                "/data/PS5LM/settings.json",
                """{"auto_load":false,"default_model":"/data/PS5LM/models/a.gguf","sounds":false}""");
        var runtime = new ConsoleRuntime(
            "ps5",
            new PS5Options { Host = "ps5", DisplayName = "Den" },
            new FakeConsole(fs).ToConnectors(),
            TimeProvider.System,
            ConsoleSource.User);
        runtime.Store.Publish(await runtime.Status.RefreshAsync(CancellationToken.None));
        var registry = new PageRegistry(runtime);
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(new TransferService(new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddSingleton(sp => new ModelDeletionService(sp.GetRequiredService<TransferService>()));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<Models>(p => p.Add(c => c.ConsoleId, "ps5"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Load a model when the app starts", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Applies the next time the app starts", cut.Markup, StringComparison.Ordinal);
            Assert.Contains(">Default<", cut.Markup, StringComparison.Ordinal);
        });

        var toggle = cut.Find(".mud-switch input");
        Assert.False(toggle.HasAttribute("checked"));
        await cut.InvokeAsync(() => toggle.Change(true));

        cut.WaitForAssertion(() =>
        {
            var json = JsonNode.Parse(fs.Text("/data/PS5LM/settings.json")!)!;
            Assert.True(json["auto_load"]!.GetValue<bool>());
            Assert.Equal("/data/PS5LM/models/a.gguf", json["default_model"]!.GetValue<string>());
            Assert.False(json["sounds"]!.GetValue<bool>());
        });
    }

    [Fact]
    public async Task The_models_page_can_open_a_copy_for_one_model()
    {
        var fs = ConsoleFixtures.PS5LMInstalled().AddFile("/data/PS5LM/models/a.gguf", new byte[1]);
        var other = ConsoleFixtures.PS5LMInstalled();
        var den = new ConsoleRuntime("ps5", new PS5Options { Host = "ps5", DisplayName = "Den" }, new FakeConsole(fs).ToConnectors(), TimeProvider.System, ConsoleSource.User);
        var lab = new ConsoleRuntime("lab", new PS5Options { Host = "lab", DisplayName = "Lab" }, new FakeConsole(other).ToConnectors(), TimeProvider.System, ConsoleSource.User);
        den.Store.Publish(await den.Status.RefreshAsync(CancellationToken.None));
        lab.Store.Publish(await lab.Status.RefreshAsync(CancellationToken.None));
        var registry = new TwoConsoles(den, lab);
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(new TransferService(new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddSingleton(sp => new ModelDeletionService(sp.GetRequiredService<TransferService>()));
        ctx.Services.AddMudServices();

        var dialogs = ctx.Render<MudDialogProvider>();
        var cut = ctx.Render<Models>(parameters => parameters.Add(page => page.ConsoleId, "ps5"));
        cut.WaitForAssertion(() => Assert.Contains(">Copy<", cut.Markup, StringComparison.Ordinal));
        await cut.FindAll("button").Single(button => button.TextContent.Contains("Copy", StringComparison.Ordinal) && !button.TextContent.Contains("models", StringComparison.Ordinal)).ClickAsync(new MouseEventArgs());

        dialogs.WaitForAssertion(() =>
        {
            var dialog = dialogs.Find(".mud-dialog");
            Assert.Contains("a.gguf", dialog.TextContent, StringComparison.Ordinal);
            Assert.Contains("Lab", dialog.TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_models_page_names_the_model_that_is_loading()
    {
        var fs = ConsoleFixtures.PS5LMInstalled()
            .AddFile("/data/PS5LM/models/a.gguf", new byte[1])
            .AddFile("/data/PS5LM/models/b.gguf", new byte[1]);
        var runtime = new ConsoleRuntime(
            "ps5",
            new PS5Options { Host = "ps5", DisplayName = "Den" },
            new FakeConsole(fs).ToConnectors(),
            TimeProvider.System,
            ConsoleSource.User);
        runtime.Store.Publish((await runtime.Status.RefreshAsync(CancellationToken.None)) with
        {
            Lifecycle = CompanionLifecycle.Loading,
            LoadingModel = "/data/PS5LM/models/b.gguf",
        });
        var registry = new PageRegistry(runtime);
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(new TransferService(new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddSingleton(sp => new ModelDeletionService(sp.GetRequiredService<TransferService>()));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<Models>(p => p.Add(c => c.ConsoleId, "ps5"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Loading b.gguf...", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Loading", cut.Find(".model-loading-chip").TextContent, StringComparison.Ordinal);
            Assert.Equal("true", cut.Find(".model-loading-chip .mud-progress-circular").GetAttribute("aria-hidden"));
        });
    }

    [Fact]
    public async Task The_models_page_reports_an_unnamed_load_started_on_the_console()
    {
        var fs = ConsoleFixtures.PS5LMInstalled().AddFile("/data/PS5LM/models/a.gguf", new byte[1]);
        var runtime = new ConsoleRuntime(
            "ps5",
            new PS5Options { Host = "ps5", DisplayName = "Den" },
            new FakeConsole(fs).ToConnectors(),
            TimeProvider.System,
            ConsoleSource.User);
        runtime.Store.Publish((await runtime.Status.RefreshAsync(CancellationToken.None)) with
        {
            Lifecycle = CompanionLifecycle.Loading,
        });
        var registry = new PageRegistry(runtime);
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(new TransferService(new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddSingleton(sp => new ModelDeletionService(sp.GetRequiredService<TransferService>()));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<Models>(p => p.Add(c => c.ConsoleId, "ps5"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Loading a model on the console...", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("model-loading-chip", cut.Markup, StringComparison.Ordinal);
        });
    }

    private sealed class PageRegistry(ConsoleRuntime console) : IConsoleRegistry
    {
        public IReadOnlyList<ConsoleRuntime> All { get; } = [console];

        public event Action<ConsoleChange>? Changing { add { } remove { } }

        public event Action<ConsoleChange>? Changed { add { } remove { } }

        public ConsoleRuntime? Find(string? id) =>
            string.Equals(id, console.Id, StringComparison.OrdinalIgnoreCase) ? console : null;

        public ConsoleEditResult Add(string id, PS5Options options) => throw new NotSupportedException();

        public ConsoleEditResult Update(string id, PS5Options options, string? newId = null) => throw new NotSupportedException();

        public ConsoleEditResult Remove(string id) => throw new NotSupportedException();
    }

    private sealed class TwoConsoles(params ConsoleRuntime[] consoles) : IConsoleRegistry
    {
        public IReadOnlyList<ConsoleRuntime> All { get; } = consoles;

        public event Action<ConsoleChange>? Changing { add { } remove { } }

        public event Action<ConsoleChange>? Changed { add { } remove { } }

        public ConsoleRuntime? Find(string? id) =>
            consoles.FirstOrDefault(console => string.Equals(console.Id, id, StringComparison.OrdinalIgnoreCase));

        public ConsoleEditResult Add(string id, PS5Options options) => throw new NotSupportedException();

        public ConsoleEditResult Update(string id, PS5Options options, string? newId = null) => throw new NotSupportedException();

        public ConsoleEditResult Remove(string id) => throw new NotSupportedException();
    }
}
