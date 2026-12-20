using Bunit;

using Microsoft.Extensions.DependencyInjection;

using MudBlazor;
using MudBlazor.Services;

using PS5LM.Companion.App.Components;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.App;

public sealed class ConsoleUpdateDialogTests : BunitContext, IAsyncLifetime
{
    private readonly ConsoleRegistry _registry = new(new ConsolesOptions(), new FakeConnectorFactory(), TimeProvider.System);

    public ConsoleUpdateDialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<IConsoleRegistry>(_registry);
        var transfers = new TransferService(new FakeHub(), _registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System);
        Services.AddSingleton(transfers);
        Services.AddSingleton(ProvisioningFixtures.Idle(_registry, transfers));
        Services.AddSingleton(new ConsoleSettingsService(_registry, transfers, new HybridInferencePools(new InferenceOptions(), _registry)));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync()
    {
        _registry.Dispose();
        await DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
    }

    [Theory]
    [InlineData("voidshell", "VoidShell")]
    [InlineData("ftpsrv", "ftpsrv")]
    [InlineData("shadowmountplus", "ShadowMountPlus")]
    public async Task Restart_is_preselected_when_a_restartable_payload_is_outdated(string id, string name)
    {
        AddConsole("den", [new ComponentUpdate(id, name, "pin", "outdated")]);

        var cut = await ShowAsync("den");

        Assert.True(RestartSwitch(cut).HasAttribute("checked") || RestartInput(cut).GetAttribute("aria-checked") == "true" || RestartChecked(cut));
        Assert.False(RestartDisabled(cut));
    }

    [Theory]
    [InlineData("elfldr", "elfldr")]
    [InlineData("onionhen", "OnionHEN")]
    public async Task Restart_stays_off_when_only_a_non_restartable_payload_is_outdated(string id, string name)
    {
        AddConsole("den", [new ComponentUpdate(id, name, "pin", "outdated")]);

        var cut = await ShowAsync("den");

        Assert.False(RestartChecked(cut));
    }

    [Fact]
    public async Task Restart_stays_off_when_nothing_is_outdated()
    {
        AddConsole("den", []);

        var cut = await ShowAsync("den");

        Assert.False(RestartChecked(cut));
    }

    [Fact]
    public async Task Check_only_disables_restart()
    {
        AddConsole("den", [new ComponentUpdate("voidshell", "VoidShell", "v1.2.0", "1.1.1-nefarius.4 -> v1.2.0")]);
        var cut = await ShowAsync("den");
        Assert.True(RestartChecked(cut));

        CheckOnlySwitch(cut).QuerySelector("input")!.Change(true);

        cut.WaitForAssertion(() => Assert.True(RestartDisabled(cut)));
    }

    private void AddConsole(string id, IReadOnlyList<ComponentUpdate> outdated)
    {
        Assert.True(_registry.Add(id, new PS5Options { Host = "10.0.0.8", DisplayName = "Den" }).Succeeded);
        _registry.Find(id)!.Store.Publish(CompanionStatus.Initial with
        {
            Updates = new ComponentUpdateStatus(outdated, DateTimeOffset.UtcNow, false, null),
        });
    }

    private async Task<IRenderedComponent<MudDialogProvider>> ShowAsync(string consoleId)
    {
        var cut = Render<MudDialogProvider>();
        var dialogs = Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters<ConsoleUpdateDialog> { { dialog => dialog.ConsoleId, consoleId } };
        await cut.InvokeAsync(() => dialogs.ShowAsync<ConsoleUpdateDialog>("Update console", parameters));
        cut.WaitForAssertion(() => Assert.Contains("Restart updated payloads that are still running", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private static AngleSharp.Dom.IElement RestartSwitch(IRenderedComponent<MudDialogProvider> cut) =>
        cut.FindAll(".mud-switch").Single(item => item.TextContent.Contains("Restart updated payloads that are still running", StringComparison.Ordinal));

    private static AngleSharp.Dom.IElement CheckOnlySwitch(IRenderedComponent<MudDialogProvider> cut) =>
        cut.FindAll(".mud-switch").Single(item => item.TextContent.Contains("Only check, change nothing", StringComparison.Ordinal));

    private static AngleSharp.Dom.IElement RestartInput(IRenderedComponent<MudDialogProvider> cut) =>
        RestartSwitch(cut).QuerySelector("input")!;

    private static bool RestartChecked(IRenderedComponent<MudDialogProvider> cut)
    {
        var input = RestartInput(cut);
        return input.HasAttribute("checked")
            || string.Equals(input.GetAttribute("aria-checked"), "true", StringComparison.OrdinalIgnoreCase)
            || RestartSwitch(cut).ClassList.Contains("mud-checked");
    }

    private static bool RestartDisabled(IRenderedComponent<MudDialogProvider> cut)
    {
        var input = RestartInput(cut);
        return input.HasAttribute("disabled")
            || RestartSwitch(cut).ClassList.Contains("mud-disabled")
            || RestartSwitch(cut).QuerySelector(".mud-disabled") is not null;
    }
}
