using System.Net;
using System.Reflection;
using System.Text;

using Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

using Microsoft.Extensions.DependencyInjection;

using MudBlazor.Services;

using PS5LM.Companion.App.Updates;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.App;

public sealed class DashboardTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/consoles/ps5")]
    [InlineData("/consoles/ps5/models")]
    [InlineData("/consoles/ps5/downloads")]
    public async Task Pages_render_the_shell_with_MudBlazor(string path)
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("PS5LM Companion", html);
        Assert.Contains("app-brand", html);
        Assert.Contains("rel=\"icon\"", html);
        Assert.Contains("apple-touch-icon", html);
        Assert.Contains("_content/MudBlazor/MudBlazor.min.js", html);
        Assert.Contains("_framework/blazor.web.js", html);
        Assert.Contains("<h1", html);
        Assert.Contains("aria-label=\"Toggle navigation menu\"", html);
        var version = typeof(PS5LM.Companion.App.Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Contains("app-version", html);
        Assert.Contains("mud-tooltip-root", html);
        Assert.Contains($"aria-label=\"Version v{version}\"", html);
        Assert.Contains($"v{version}", html);
        Assert.Contains("href=\"https://github.com/nefarius/PS5LM.Companion/\"", html);
        Assert.Contains("href=\"about\"", html);
        Assert.Contains("aria-label=\"Check for updates now\"", html);
        Assert.Contains("aria-label=\"PS5LM Companion on GitHub\"", html);
        Assert.Contains("target=\"_blank\"", html);
    }

    [Fact]
    public async Task An_interactive_render_links_the_version_chip_to_a_newer_release()
    {
        const string releaseUrl = "https://github.com/nefarius/PS5LM.Companion/releases/tag/v9.9.9";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"tag_name":"v9.9.9","html_url":"{{releaseUrl}}","draft":false,"prerelease":false}""",
                Encoding.UTF8,
                "application/json"),
        });
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(checker);
        var registry = new EmptyRegistry();
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(new TransferService(
            new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() =>
        {
            var chip = cut.Find(".app-version");
            Assert.Contains("mud-chip-color-warning", chip.GetAttribute("class"));
            Assert.Equal(releaseUrl, chip.GetAttribute("href"));
            Assert.Equal("_blank", chip.GetAttribute("target"));
            Assert.Contains("noopener", chip.GetAttribute("rel"));
            Assert.Contains("v1.0.0 · v9.9.9 available", chip.TextContent);
        });
    }

    [Fact]
    public async Task Checking_for_updates_now_replaces_the_cached_version_chip()
    {
        const string releaseUrl = "https://github.com/nefarius/PS5LM.Companion/releases/tag/v9.9.9";
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            var tag = call == 1 ? "v1.0.0" : "v9.9.9";
            var page = call == 1
                ? "https://github.com/nefarius/PS5LM.Companion/releases/tag/v1.0.0"
                : releaseUrl;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"tag_name":"{{tag}}","html_url":"{{page}}","draft":false,"prerelease":false}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(checker);
        var registry = new EmptyRegistry();
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(new TransferService(
            new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() =>
        {
            var chip = cut.Find(".app-version");
            Assert.Contains("v1.0.0", chip.TextContent);
            Assert.DoesNotContain("mud-chip-color-warning", chip.GetAttribute("class"));
            Assert.Equal("Check for updates now", cut.Find(".app-version-check").GetAttribute("aria-label"));
        });

        await cut.Find(".app-version-check").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            var chip = cut.Find(".app-version");
            Assert.Contains("mud-chip-color-warning", chip.GetAttribute("class"));
            Assert.Equal(releaseUrl, chip.GetAttribute("href"));
            Assert.Contains("v1.0.0 · v9.9.9 available", chip.TextContent);
        });
        Assert.Contains("Version v9.9.9 is available.", cut.Markup);
    }

    [Fact]
    public async Task A_check_does_not_claim_the_build_is_current_when_its_version_is_unknown()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"tag_name":"v1.0.0","html_url":"https://github.com/nefarius/PS5LM.Companion/releases/tag/v1.0.0","draft":false,"prerelease":false}""",
                Encoding.UTF8,
                "application/json"),
        });
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion(null));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(checker);
        var registry = new EmptyRegistry();
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(new TransferService(
            new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() => Assert.Contains("unknown", cut.Find(".app-version").TextContent));
        await cut.Find(".app-version-check").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => Assert.Contains("The running version could not be determined.", cut.Markup));
        Assert.DoesNotContain("You are running the latest version.", cut.Markup);
    }

    [Fact]
    public async Task The_nav_menu_expands_and_collapses_every_console()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(checker);
        var registry = new FixedRegistry(NavConsole("den", "Den"), NavConsole("living-room", "Living room"));
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(IdleTransfers(registry));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        Assert.Empty(cut.FindAll(".mud-nav-group .mud-expanded"));

        await OpenConsoleMenu(cut);
        MenuItem(cut, "Expand all consoles").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".mud-nav-group .mud-expanded").Count));

        await OpenConsoleMenu(cut);
        MenuItem(cut, "Collapse all consoles").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mud-nav-group .mud-expanded")));
    }

    [Fact]
    public async Task The_nav_menu_restores_each_consoles_expansion_and_saves_a_change()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("sessionStorage.getItem", "ps5lm.nav.open")
            .SetResult("""{"den":true,"living-room":false}""");
        ctx.Services.AddSingleton(checker);
        var registry = new FixedRegistry(NavConsole("den", "Den"), NavConsole("living-room", "Living room"));
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(IdleTransfers(registry));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find(".mud-nav-group[aria-label='Den'] .mud-expanded"));
            Assert.Empty(cut.FindAll(".mud-nav-group[aria-label='Living room'] .mud-expanded"));
        });
        Assert.DoesNotContain(ctx.JSInterop.Invocations, call => call.Identifier == "sessionStorage.setItem");

        cut.Find(".mud-nav-group[aria-label='Den'] button").Click();

        cut.WaitForAssertion(() =>
        {
            var saved = ctx.JSInterop.Invocations
                .Last(call => call.Identifier == "sessionStorage.setItem")
                .Arguments[1]?.ToString();
            Assert.Contains("\"den\":false", saved, StringComparison.Ordinal);
            Assert.Contains("\"living-room\":false", saved, StringComparison.Ordinal);
            Assert.Empty(cut.FindAll(".mud-nav-group .mud-expanded"));
        });
    }

    [Fact]
    public async Task The_nav_menu_leaves_an_untouched_console_out_of_the_saved_choice()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("sessionStorage.getItem", "ps5lm.nav.open")
            .SetResult("""{"den":true}""");
        ctx.Services.AddSingleton(checker);
        var registry = new FixedRegistry(NavConsole("den", "Den"), NavConsole("living-room", "Living room"));
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(IdleTransfers(registry));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find(".mud-nav-group[aria-label='Den'] .mud-expanded"));
            Assert.Empty(cut.FindAll(".mud-nav-group[aria-label='Living room'] .mud-expanded"));
        });

        cut.Find(".mud-nav-group[aria-label='Den'] button").Click();

        cut.WaitForAssertion(() =>
        {
            var saved = ctx.JSInterop.Invocations
                .Last(call => call.Identifier == "sessionStorage.setItem")
                .Arguments[1]?.ToString();
            Assert.Contains("\"den\":false", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("living-room", saved, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_nav_menu_opens_the_current_console_when_it_has_no_saved_choice()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("sessionStorage.getItem", "ps5lm.nav.open")
            .SetResult("""{"den":true}""");
        ctx.Services.AddSingleton(checker);
        var registry = new FixedRegistry(NavConsole("den", "Den"), NavConsole("living-room", "Living room"));
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(IdleTransfers(registry));
        ctx.Services.AddMudServices();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/consoles/living-room");

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(cut.Find(".mud-nav-group[aria-label='Living room'] .mud-expanded"));
            Assert.DoesNotContain(ctx.JSInterop.Invocations, call => call.Identifier == "sessionStorage.setItem");
        });
    }

    [Fact]
    public async Task The_nav_shows_a_description_only_when_one_is_set()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler, disposeHandler: false);
        var checker = new LatestReleaseChecker(http, new FixedVersion("1.0.0"));
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(checker);
        var registry = new FixedRegistry(
            NavConsole("den", "Den", "Overnight jobs"),
            NavConsole("living-room", "Living room"),
            NavConsole("lab", "Lab", "   "));
        ctx.Services.AddSingleton<IConsoleRegistry>(registry);
        ctx.Services.AddSingleton(ProvisioningFixtures.Idle(registry, IdleTransfers(registry)));
        ctx.Services.AddSingleton(IdleTransfers(registry));
        ctx.Services.AddMudServices();

        var cut = ctx.Render<PS5LM.Companion.App.Components.Layout.MainLayout>();

        var description = cut.Find(".mud-nav-group[aria-label='Den'] .nav-console-description");
        Assert.Equal("Overnight jobs", description.TextContent.Trim());
        Assert.Contains("mud-typography-caption", description.ClassName, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".mud-nav-group[aria-label='Living room'] .nav-console-description"));
        Assert.Empty(cut.FindAll(".mud-nav-group[aria-label='Lab'] .nav-console-description"));
    }

    [Fact]
    public async Task The_status_page_shows_the_console_firmware()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        var console = factory.Registry.Find("ps5")!;
        console.Store.Publish(CompanionStatus.Initial with { FirmwareVersion = "10.01", UpdatedAt = DateTimeOffset.UtcNow });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("<td>Firmware</td><td>10.01</td>", html);
    }

    [Fact]
    public async Task The_status_page_and_overview_show_the_installed_app_version()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        await factory.WaitForFirstCheckAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        factory.Registry.Find("den")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            Variant = PS5Variant.PS5LM,
            AppVersion = "0.11.0",
            UpdatedAt = checkedAt,
            AppControl = new AppControlStatus(
                true,
                "VoidShell",
                "V1.1",
                "",
                [
                    new AppVariantStatus(PS5Variant.PS5LM, "PPSA99575", "PS5LM", true, AppRunState.NotRunning, true),
                    new AppVariantStatus(PS5Variant.PS5LMPlus, "PPSA99581", "PS5LM Plus", true, AppRunState.NotRunning, true),
                ]),
        });
        factory.Registry.Find("room")!.Store.Publish(CompanionStatus.Initial with
        {
            Variant = PS5Variant.PS5LMPlus,
            AppVersion = "0.8.2",
            UpdatedAt = checkedAt,
        });
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/den");
        var overview = await client.GetStringAsync("/");

        Assert.Contains("<td>App</td><td>PS5LM 0.11.0</td>", status);
        Assert.Contains("0.11.0", VersionInAppRow(status, "PS5LM"), StringComparison.Ordinal);
        Assert.DoesNotContain("0.11.0", VersionInAppRow(status, "PS5LM Plus"), StringComparison.Ordinal);
        Assert.Contains("<td>App</td><td>PS5LM 0.11.0</td>", overview);
        Assert.Contains("<td>App</td><td>PS5LM Plus 0.8.2</td>", overview);
    }

    [Fact]
    public async Task A_stopped_app_replaces_no_model_loaded_on_the_overview_and_status_page()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        await factory.WaitForFirstCheckAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        factory.Registry.Find("den")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.AppAvailableNoModel,
            Variant = PS5Variant.PS5LM,
            UpdatedAt = checkedAt,
            AppControl = new AppControlStatus(
                true,
                "VoidShell",
                "V1.1",
                "",
                [
                    new AppVariantStatus(PS5Variant.PS5LM, "PPSA99575", "PS5LM", true, AppRunState.NotRunning, true),
                    new AppVariantStatus(PS5Variant.PS5LMPlus, "PPSA99581", "PS5LM Plus", false, AppRunState.Unknown, false),
                ]),
        });
        factory.Registry.Find("room")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.AppAvailableNoModel,
            Variant = PS5Variant.PS5LM,
            UpdatedAt = checkedAt,
        });
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/den");
        var overview = await client.GetStringAsync("/");

        var state = StateChip(status);
        Assert.Equal("App not running", state.Text);
        Assert.Contains("mud-chip-color-error", state.Class, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"App not running\"", status, StringComparison.Ordinal);
        Assert.Contains("den · 127.0.0.1", status, StringComparison.Ordinal);
        Assert.Contains("App not running", status, StringComparison.Ordinal);

        var stopped = OverviewChip(overview, "den");
        var waiting = OverviewChip(overview, "room");
        Assert.Equal("App not running", stopped.Text);
        Assert.Contains("mud-chip-color-error", stopped.Class, StringComparison.Ordinal);
        Assert.Equal("No model loaded", waiting.Text);
        Assert.Contains("mud-chip-color-warning", waiting.Class, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_known_app_without_a_readable_version_says_so()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        await factory.WaitForFirstCheckAsync();
        factory.Registry.Find("den")!.Store.Publish(CompanionStatus.Initial with
        {
            Variant = PS5Variant.PS5LM,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/den");
        var overview = await client.GetStringAsync("/");

        Assert.Contains("<td>App</td><td>PS5LM (version unknown)</td>", status);
        Assert.Contains("<td>App</td><td>PS5LM (version unknown)</td>", overview);
    }

    [Fact]
    public async Task The_status_page_explains_how_payloads_are_checked()
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("Payloads", html);
        Assert.Contains("Network services are checked directly on their ports", html);
        Assert.Contains("background payloads are verified through Payload Manager's process list", html);
        Assert.Contains("kstuff-lite", html);
        Assert.DoesNotContain("semver", html);
        Assert.DoesNotContain("legacy", html);
        Assert.DoesNotContain("<c>", html);
        Assert.DoesNotContain("only means Payload Manager sent the file", html);
        Assert.DoesNotContain("Launch recorded means Payload Manager sent the payload", html);
        Assert.Contains("ps5 · 127.0.0.1", html);
        Assert.Contains("mud-text-secondary", html);
        Assert.DoesNotContain("mud-secondary-text", html);
    }

    [Fact]
    public async Task Launch_recorded_is_explained_only_when_a_payload_has_that_state()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        var console = factory.Registry.Find("ps5")!;
        console.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            Dependencies =
            [
                new DependencyStatus("kstuff-lite", "kstuff-lite", DependencyRequirement.Required, DependencyPresence.Installed, DependencyHealth.Verified, false, "kstuff-lite is running."),
            ],
        });
        using var client = factory.CreateClient();

        var verified = await client.GetStringAsync("/consoles/ps5");
        Assert.DoesNotContain("Launch recorded means Payload Manager sent the payload", verified);

        console.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            Dependencies =
            [
                new DependencyStatus("kstuff-lite", "kstuff-lite", DependencyRequirement.Required, DependencyPresence.Installed, DependencyHealth.LaunchRecorded, false, "Payload Manager recorded a launch."),
            ],
        });

        var recorded = await client.GetStringAsync("/consoles/ps5");
        Assert.Contains("Launch recorded", recorded);
        Assert.Contains("Launch recorded means Payload Manager sent the payload, though its process list could not be read to confirm it is still running.", recorded);
    }

    [Fact]
    public async Task An_unknown_console_explains_itself()
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/missing");
        var models = await client.GetStringAsync("/consoles/missing/models");
        var downloads = await client.GetStringAsync("/consoles/missing/downloads");

        Assert.Contains("Console not found", status);
        Assert.Contains("Back to overview", status);
        Assert.Contains("Console not found", models);
        Assert.Contains("Console not found", downloads);
    }

    [Fact]
    public async Task The_drawer_links_each_console_to_its_pages()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["living-room", "den"] };
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/living-room");

        Assert.Contains("living-room", html);
        Assert.Contains("den", html);
        Assert.Contains("consoles/living-room/models", html);
        Assert.Contains("consoles/den/downloads", html);
        Assert.Contains("living-room · 127.0.0.1", html);
        Assert.DoesNotContain("den · 127.0.0.1", html);
    }

    [Fact]
    public async Task The_status_page_shows_a_location_and_other_console_pages_do_not()
    {
        await using var factory = new CompanionFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["PS5:Consoles:ps5:DisplayName"] = "Den",
                ["PS5:Consoles:ps5:Description"] = "Overnight jobs",
                ["PS5:Consoles:ps5:Location"] = "Rack 2",
            },
        };
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/ps5");
        var models = await client.GetStringAsync("/consoles/ps5/models");
        var downloads = await client.GetStringAsync("/consoles/ps5/downloads");

        Assert.Contains("nav-console-description", status);
        Assert.Contains("Overnight jobs", status);
        Assert.Contains("console-location", status);
        Assert.Contains("Rack 2", status);
        Assert.Contains("Overnight jobs", models);
        Assert.DoesNotContain("console-location", models);
        Assert.DoesNotContain("Rack 2", models);
        Assert.Contains("Overnight jobs", downloads);
        Assert.DoesNotContain("console-location", downloads);
        Assert.DoesNotContain("Rack 2", downloads);
    }

    [Fact]
    public async Task A_console_without_metadata_omits_the_nav_subtitle_and_status_location()
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/ps5");

        Assert.DoesNotContain("nav-console-description", status);
        Assert.DoesNotContain("console-location", status);
    }

    [Theory]
    [InlineData("/consoles/ps5", "PS5LM Companion - Status - ps5")]
    [InlineData("/consoles/ps5/models", "PS5LM Companion - Models - ps5")]
    [InlineData("/consoles/ps5/downloads", "PS5LM Companion - Downloads - ps5")]
    [InlineData("/inference", "PS5LM Companion - Inference gateway")]
    [InlineData("/settings/consoles", "PS5LM Companion - Consoles")]
    [InlineData("/consoles/missing", "PS5LM Companion - Console not found")]
    public async Task Every_page_title_is_prefixed_with_the_app_name(string path, string title)
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains($"<title>{title}</title>", html);
    }

    [Fact]
    public async Task The_overview_title_is_prefixed_with_the_app_name()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/");

        Assert.Contains("<title>PS5LM Companion - Overview</title>", html);
    }

    [Fact]
    public async Task An_unknown_address_renders_the_not_found_page()
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/no-such-page");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("<title>PS5LM Companion - Page not found</title>", html);
        Assert.Contains("This page does not exist.", html);
        Assert.Contains("app-brand", html);
    }

    [Theory]
    [InlineData("POST", "/no-such-page", HttpStatusCode.MethodNotAllowed)]
    [InlineData("HEAD", "/no-such-page", HttpStatusCode.NotFound)]
    [InlineData("GET", "/API/missing", HttpStatusCode.NotFound)]
    [InlineData("GET", "/V1/missing", HttpStatusCode.NotFound)]
    [InlineData("GET", "/_Blazor/missing", HttpStatusCode.NotFound)]
    [InlineData("GET", "/Health/missing", HttpStatusCode.NotFound)]
    public async Task Non_get_and_mixed_case_service_misses_are_not_the_not_found_page(string method, string path, HttpStatusCode status)
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(status, response.StatusCode);
        Assert.DoesNotContain("Page not found", body);
        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/models")]
    [InlineData("/transfers")]
    public async Task The_old_pages_are_gone(string path)
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task One_console_opens_straight_on_its_status_page()
    {
        await using var factory = new CompanionFactory();
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.EndsWith("/consoles/ps5", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_overview_summarises_every_console()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        await factory.WaitForFirstCheckAsync();

        var checkedAt = DateTimeOffset.UtcNow;
        factory.Registry.Find("den")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            Variant = PS5Variant.PS5LM,
            LoadedModel = "qwen.gguf",
            FirmwareVersion = "13.40",
            Telemetry = new TelemetrySnapshot(10, 4, 0, 12.5, 40, checkedAt),
            Sensors = new ConsoleSensors(61.2, null, null, null,
            [
                new DriveSpace("/system_tmp", 2_000_000, 100),
                new DriveSpace("/data", 1000, 250),
            ]),
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = false,
            Dependencies =
            [
                new DependencyStatus("kstuff-lite", "kstuff-lite", DependencyRequirement.Required, DependencyPresence.NotInstalled, DependencyHealth.Unavailable, false, "Missing"),
            ],
        });
        factory.Registry.Find("room")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Disconnected,
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            Dependencies = [],
            Updates = new ComponentUpdateStatus(
                [new ComponentUpdate("voidshell", "VoidShell", "v1.1.1-nefarius.4", "1.0.0 -> v1.1.1-nefarius.4")],
                checkedAt,
                false,
                null)
            {
                Settings = [new SettingDrift("autoload-delay", "Autoload countdown", "10 s", "The countdown is 3 s.")],
            },
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/");

        Assert.Contains("Overview", html);
        Assert.Contains("2 consoles", html);
        Assert.Contains("1 ready", html);
        Assert.Contains("0 generating", html);
        Assert.Contains("1 offline", html);
        Assert.Contains("den", html);
        Assert.Contains("room", html);
        Assert.Contains("qwen.gguf", html);
        Assert.Contains("<td>Firmware</td><td>13.40</td>", html);
        Assert.Contains("<td>Firmware</td><td>n/a</td>", html);
        Assert.Matches(@"12[.,]5 tokens/s", html);
        Assert.Matches(@"61[.,]2", html);
        Assert.Contains("250 B free", html);
        Assert.DoesNotContain("100 B free", html);
        Assert.Contains("Unload the model on den", html);
        Assert.Contains("Payload Manager unreachable", html);
        Assert.Contains("Required payloads missing", html);
        Assert.Contains("Updates available", html);
        Assert.Contains("Boot settings out of date", html);
        Assert.Matches("href=\"consoles/[^\"]+#boot-settings\"", html);
    }

    [Fact]
    public async Task The_status_page_and_overview_name_the_model_that_is_loading()
    {
        await using var factory = new CompanionFactory { ConsoleIds = ["den", "room"] };
        await factory.WaitForFirstCheckAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        factory.Registry.Find("den")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Loading,
            Variant = PS5Variant.PS5LM,
            LoadingModel = "/data/PS5LM/models/b.gguf",
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            Dependencies = [],
        });
        factory.Registry.Find("room")!.Store.Publish(CompanionStatus.Initial with
        {
            Lifecycle = CompanionLifecycle.Ready,
            Variant = PS5Variant.PS5LM,
            LoadedModel = "/data/PS5LM/models/a.gguf",
            LoadingModel = "/data/PS5LM/models/c.gguf",
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            Dependencies = [],
        });
        using var client = factory.CreateClient();

        var status = await client.GetStringAsync("/consoles/den");
        var overview = await client.GetStringAsync("/");
        var models = await client.GetStringAsync("/consoles/den/models");

        Assert.Contains("<td>Loading model</td><td>b.gguf</td>", status);
        Assert.Contains("Loading b.gguf", status);
        Assert.Contains("<td>Loading model</td><td>b.gguf</td>", overview);
        Assert.Contains("<td>Loaded model</td><td>/data/PS5LM/models/a.gguf</td>", overview);
        Assert.Contains("<td>Loading model</td><td>c.gguf</td>", overview);
        Assert.Contains("Loading b.gguf...", models);
    }

    [Fact]
    public async Task The_status_page_flags_outdated_payloads_and_apps()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        factory.Registry.Find("ps5")!.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = checkedAt,
            PayloadManagerAvailable = true,
            PayloadManagerVersion = "0.6.5",
            AppControl = new AppControlStatus(
                true,
                "VoidShell",
                "V1.1",
                "",
                [new AppVariantStatus(PS5Variant.PS5LMPlus, "PPSA99581", "PS5LM Plus", true, AppRunState.NotRunning, true)]),
            Updates = new ComponentUpdateStatus(
                [
                    new ComponentUpdate("kstuff-lite", "kstuff-lite", "v1.11", "stored file differs from v1.11"),
                    new ComponentUpdate("onionhen", "OnionHEN", "v1.0.0-beta9", "stored file differs from v1.0.0-beta9"),
                    new ComponentUpdate(PayloadDependencies.ManagerId, "Payload Manager", "0.6.6", "0.6.5 -> 0.6.6"),
                    new ComponentUpdate("ps5lmplus", "PS5LM Plus", "v0.8.3", "installed build differs from v0.8.3"),
                ],
                checkedAt,
                false,
                null),
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("components differ from this companion", html);
        Assert.Contains("<strong>kstuff-lite</strong>: stored file differs from v1.11", html);
        Assert.Contains("<strong>OnionHEN</strong>: stored file differs from v1.0.0-beta9", html);
        Assert.Contains("<strong>PS5LM Plus</strong>: installed build differs from v0.8.3", html);
        Assert.Contains("<details class=\"alert-details\">", html);
        Assert.Contains("CLI command and restart notes", html);
        Assert.Contains("Update available", html);
        Assert.Matches("etaHEN or onionHEN[\\s\\S]{0,500}Update available", html);
        Assert.Contains("<td>Payload Manager</td>", html);
        Assert.Matches("Payload Manager</td>[\\s\\S]{0,600}0\\.6\\.5[\\s\\S]{0,500}Update available", html);
        Assert.Contains("update --host 127.0.0.1 --apps", html);
        Assert.Contains("POSIX or cmd.exe", html);
        Assert.Contains("--restart", html);
        Assert.Contains("--restart-apps", html);
        Assert.Contains("replaces its own running copy", html);
        Assert.Contains("console reboot can recover", html);
    }

    [Fact]
    public async Task The_status_page_update_command_includes_non_default_console_ports()
    {
        await using var factory = new CompanionFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["PS5:Consoles:ps5:FtpPort"] = "2122",
                ["PS5:Consoles:ps5:PayloadManagerUrl"] = "http://127.0.0.1:9000/",
            },
        };
        await factory.WaitForFirstCheckAsync();
        factory.Registry.Find("ps5")!.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Updates = new ComponentUpdateStatus(
                [new ComponentUpdate("kstuff-lite", "kstuff-lite", "v1.11", "stored file differs from v1.11")],
                DateTimeOffset.UtcNow,
                false,
                null),
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("update --host 127.0.0.1 --payload-manager-url http://127.0.0.1:9000/ --ftp-port 2122", html);
        Assert.DoesNotContain("update --host 127.0.0.1 --apps", html);
    }

    [Fact]
    public async Task The_status_page_shows_a_failed_file_check_beside_the_last_checked_time()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        var checkedAt = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Registry.Find("ps5")!.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = checkedAt,
            Updates = new ComponentUpdateStatus([], checkedAt, false, "ftpsrv is not answering on port 2121."),
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("The last update check or boot-settings change failed: ftpsrv is not answering on port 2121.", html);
        Assert.DoesNotContain("differ from this companion's pinned versions", html);
    }

    [Fact]
    public async Task The_status_page_flags_boot_settings_and_offers_the_fix_command()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        factory.Registry.Find("ps5")!.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Updates = new ComponentUpdateStatus([], DateTimeOffset.UtcNow, false, null)
            {
                Settings =
                [
                    new SettingDrift("autoload-delay", "Autoload countdown", "10 s", "The countdown is 3 s. The recommendation is at least 10 s."),
                    new SettingDrift("onionhen-kstuff", "OnionHEN bundled kstuff", "off", "OnionHEN still loads its bundled kstuff."),
                ],
            },
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("Boot settings differ from the recommendation", html);
        Assert.Contains("does not restart any payload", html);
        Assert.Contains("Autoload countdown: The countdown is 3 s.", html);
        Assert.Contains("OnionHEN bundled kstuff:", html);
        Assert.Contains("Fix settings", html);
        Assert.Contains("id=\"boot-settings\" tabindex=\"-1\"", html);
        Assert.Contains("update --host 127.0.0.1 --settings", html);
        Assert.DoesNotContain("differ from this companion's pinned versions", html);
    }

    [Fact]
    public async Task The_status_page_shows_a_boot_setting_warning_that_is_not_drift()
    {
        await using var factory = new CompanionFactory();
        await factory.WaitForFirstCheckAsync();
        factory.Registry.Find("ps5")!.Store.Publish(CompanionStatus.Initial with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Updates = new ComponentUpdateStatus([], DateTimeOffset.UtcNow, false, null)
            {
                Warnings = ["/data/OnionHEN/config.ini does not exist yet, so bundled kstuff is not confirmed off."],
            },
        });
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/consoles/ps5");

        Assert.Contains("bundled kstuff is not confirmed off", html);
        Assert.DoesNotContain("The last update check or boot-settings change failed", html);
        Assert.DoesNotContain("Boot settings differ from the recommendation", html);
    }

    [Fact]
    public async Task The_dashboard_is_behind_the_access_token()
    {
        await using var factory = new CompanionFactory { AccessToken = "secret" };
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var anonymous = await client.GetAsync("/consoles/ps5/models");
        using var circuit = await client.PostAsync("/_blazor/negotiate", null);
        using var login = await LoginHelper.SignInAsync(client, "secret");
        using var signedIn = await client.GetAsync("/consoles/ps5/models");

        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, circuit.StatusCode);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
    }

    private sealed class FixedVersion(string? version) : IAssemblyVersionSource
    {
        public string? TryGetVersion() => version;
    }

    private static TransferService IdleTransfers(IConsoleRegistry registry) =>
        new(new FakeHub(), registry, new MemoryTransferStore(), new TransferOptions(), TimeProvider.System);

    private static ConsoleRuntime NavConsole(string id, string name, string? description = null) =>
        new(id, new PS5Options { Host = "10.0.0.8", DisplayName = name, Description = description }, new FakeConsole().ToConnectors(), TimeProvider.System, ConsoleSource.User);

    private static (string Text, string Class) StateChip(string html)
    {
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        var row = document.QuerySelectorAll("tr").Single(candidate =>
            candidate.QuerySelector("td")?.TextContent.Trim() == "State");
        var chip = row.QuerySelector(".mud-chip")!;
        return (chip.TextContent.Trim(), chip.ClassName ?? "");
    }

    private static (string Text, string Class) OverviewChip(string html, string consoleId)
    {
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        var title = document.QuerySelectorAll("a").Single(link =>
            link.GetAttribute("href") == $"consoles/{consoleId}"
            && link.ClassName?.Contains("mud-typography-h6", StringComparison.Ordinal) == true);
        var chip = title.ParentElement!.QuerySelector(".mud-chip")!;
        return (chip.TextContent.Trim(), chip.ClassName ?? "");
    }

    private static string VersionInAppRow(string html, string appName)
    {
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        var row = document.QuerySelectorAll("tr").Single(candidate => Cell(candidate, "App") == appName);
        return Cell(row, "Version");
    }

    private static string Cell(AngleSharp.Dom.IElement row, string label) =>
        row.QuerySelector($"td[data-label=\"{label}\"]")?.TextContent.Trim() ?? "";

    private static async Task OpenConsoleMenu(IRenderedComponent<PS5LM.Companion.App.Components.Layout.MainLayout> cut)
    {
        await cut.Find(".mud-menu-activator > div").TriggerEventAsync("oncontextmenu", new MouseEventArgs { Button = 2, ClientX = 12, ClientY = 24 });
        cut.WaitForAssertion(() => Assert.Contains("Expand all consoles", cut.Markup, StringComparison.Ordinal));
    }

    private static AngleSharp.Dom.IElement MenuItem(IRenderedComponent<PS5LM.Companion.App.Components.Layout.MainLayout> cut, string label) =>
        cut.FindAll(".mud-menu-item").Single(item => item.TextContent.Contains(label, StringComparison.Ordinal));

    private sealed class FixedRegistry(params ConsoleRuntime[] consoles) : IConsoleRegistry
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

    private sealed class EmptyRegistry : IConsoleRegistry
    {
        public IReadOnlyList<ConsoleRuntime> All { get; } = [];

        public event Action<ConsoleChange>? Changing { add { } remove { } }

        public event Action<ConsoleChange>? Changed { add { } remove { } }

        public ConsoleRuntime? Find(string? id) => null;

        public ConsoleEditResult Add(string id, PS5Options options) => throw new NotSupportedException();

        public ConsoleEditResult Update(string id, PS5Options options, string? newId = null) => throw new NotSupportedException();

        public ConsoleEditResult Remove(string id) => throw new NotSupportedException();
    }
}
