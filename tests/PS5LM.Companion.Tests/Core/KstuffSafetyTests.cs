using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

/// <summary>
/// A fresh console and the commands that touch boot settings must never leave two kstuffs loaded or armed for the next boot.
/// </summary>
public sealed class KstuffSafetyTests
{
    public enum ConsoleState
    {
        Fresh,
        Prepared,
        KstuffWithoutConfig,
        ConfigAppearsLate,
        ConfigNever,
        FtpDown,
        OldOnion,
        OnionV09,
        BootAutoloadRunning,
    }

    public enum SafetyCommand
    {
        Setup,
        Update,
        UpdateSettings,
        UpdateApps,
        UpdateRestart,
    }

    public static IEnumerable<object[]> Cases() =>
        from state in Enum.GetValues<ConsoleState>()
        from command in Enum.GetValues<SafetyCommand>()
        select new object[] { state, command };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Commands_do_not_arm_two_kstuffs(ConsoleState state, SafetyCommand command)
    {
        using var harness = await ConsoleAsync(state, command != SafetyCommand.Setup);
        var exit = command == SafetyCommand.Setup
            ? (await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None)).ExitCode
            : (await Update(harness, command).RunAsync(CancellationToken.None)).ExitCode;

        if (command is SafetyCommand.Setup or SafetyCommand.UpdateSettings)
        {
            KstuffSafety.AssertBoot(harness, exit);
        }
    }

    [Fact]
    public async Task An_onionhen_elf_that_cannot_be_read_is_unverified_and_not_launched_without_kstuff()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta9");
        var onion = new ManagedPayload("local/onionhen", null, "onionhen.elf", BootSettings.PayloadStorageRoot + "onionhen.elf");
        harness.Ports.Remove(2121);

        var mode = await BootSettings.ResolveOnionHenKstuffModeAsync(harness.Manifest, onion, harness.Services, 2121, CancellationToken.None);
        var missingPath = await BootSettings.ResolveOnionHenKstuffModeAsync(
            harness.Manifest, onion with { Path = null }, harness.Services, 2121, CancellationToken.None);

        Assert.Equal(OnionHenKstuffMode.Unverified, mode);
        Assert.Equal(OnionHenKstuffMode.Unverified, missingPath);
    }

    [Fact]
    public async Task The_guard_refuses_an_unverified_onionhen_without_a_running_kstuff()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta9");
        harness.Stored.Add(new ManagedPayload("local/onionhen", null, "onionhen.elf", null));
        harness.Processes.Remove("kstuff.elf");
        harness.Processes.Remove("kstuff-lite.elf");
        harness.KstuffCount = 0;
        harness.Ports.Add(2121);
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[kstuff]\nautoload = false\n");

        var refusal = await KstuffGuard.RefusalAsync(
            harness.Manifest.Payloads.Single(payload => payload.Id == BootSettings.OnionHenPayloadId),
            harness.Manifest,
            harness.Services,
            2121,
            CancellationToken.None);

        Assert.NotNull(refusal);
        Assert.Contains("could not be verified", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_guard_allows_unverified_legacy_bootstrap_when_config_is_missing()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v0.9.0");
        var path = BootSettings.PayloadStorageRoot + "onionhen.elf";
        harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.0.13", null, "onionhen.elf", path));
        harness.Files.AddFile(path, [1, 2, 3]);
        harness.Files.Unreadable.Add(path);
        harness.Processes.Remove("kstuff.elf");
        harness.Processes.Remove("kstuff-lite.elf");
        harness.KstuffCount = 0;
        harness.Ports.Add(2121);

        var refusal = await KstuffGuard.RefusalAsync(
            harness.Manifest.Payloads.Single(payload => payload.Id == BootSettings.OnionHenPayloadId),
            harness.Manifest,
            harness.Services,
            2121,
            CancellationToken.None);

        Assert.Null(refusal);
    }

    [Fact]
    public async Task The_guard_allows_unverified_v090_bootstrap_when_config_is_missing()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v0.9.0");
        var path = BootSettings.PayloadStorageRoot + "onionhen.elf";
        harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.9.0", null, "onionhen.elf", path));
        harness.Files.AddFile(path, [1, 2, 3]);
        harness.Files.Unreadable.Add(path);
        harness.Processes.Remove("kstuff.elf");
        harness.Processes.Remove("kstuff-lite.elf");
        harness.KstuffCount = 0;
        harness.Ports.Add(2121);

        var refusal = await KstuffGuard.RefusalAsync(
            harness.Manifest.Payloads.Single(payload => payload.Id == BootSettings.OnionHenPayloadId),
            harness.Manifest,
            harness.Services,
            2121,
            CancellationToken.None);

        Assert.Null(refusal);
    }

    [Fact]
    public async Task The_guard_refuses_unverified_relaunch_when_kstuff_runs_even_with_bundled_off_in_config()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v0.9.0");
        var path = BootSettings.PayloadStorageRoot + "onionhen.elf";
        harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.9.0", null, "onionhen.elf", path));
        harness.Files.AddFile(path, [1, 2, 3]);
        harness.Files.Unreadable.Add(path);
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[kstuff]\nautoload = false\n");
        harness.Processes.Add("kstuff-lite.elf");
        harness.KstuffCount = 1;
        harness.Ports.Add(2121);

        var refusal = await KstuffGuard.RefusalAsync(
            harness.Manifest.Payloads.Single(payload => payload.Id == BootSettings.OnionHenPayloadId),
            harness.Manifest,
            harness.Services,
            2121,
            CancellationToken.None);

        Assert.NotNull(refusal);
        Assert.Contains("could not be verified", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_guard_refuses_unverified_bootstrap_when_the_pin_is_v1_but_the_slot_is_stale()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta9");
        var path = BootSettings.PayloadStorageRoot + "onionhen.elf";
        harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.9.0", null, "onionhen.elf", path));
        harness.Files.AddFile(path, [1, 2, 3]);
        harness.Files.Unreadable.Add(path);
        harness.Processes.Remove("kstuff.elf");
        harness.Processes.Remove("kstuff-lite.elf");
        harness.KstuffCount = 0;
        harness.Ports.Add(2121);

        var refusal = await KstuffGuard.RefusalAsync(
            harness.Manifest.Payloads.Single(payload => payload.Id == BootSettings.OnionHenPayloadId),
            harness.Manifest,
            harness.Services,
            2121,
            CancellationToken.None);

        Assert.NotNull(refusal);
        Assert.Contains("could not be verified over FTP", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_guard_refuses_an_unverified_onionhen_while_kstuff_runs_even_when_autoload_is_false()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta9");
        harness.Stored.Add(new ManagedPayload("local/onionhen", null, "onionhen.elf", null));
        harness.Processes.Add("kstuff-lite.elf");
        harness.KstuffCount = 1;
        harness.Ports.Add(2121);
        var payload = harness.Manifest.Payloads.Single(item => item.Id == BootSettings.OnionHenPayloadId);

        harness.Files.AddFile("/data/OnionHEN/config.ini", "[kstuff]\nautoload = true\n");
        Assert.NotNull(await KstuffGuard.RefusalAsync(payload, harness.Manifest, harness.Services, 2121, CancellationToken.None));

        harness.Files.AddFile("/data/OnionHEN/config.ini", "[app_jailbreak]\nexact_title_ids = PPSA00001\n");
        Assert.NotNull(await KstuffGuard.RefusalAsync(payload, harness.Manifest, harness.Services, 2121, CancellationToken.None));

        harness.Files.AddFile("/data/OnionHEN/config.ini", "[kstuff]\nautoload = false\n");
        var refusal = await KstuffGuard.RefusalAsync(payload, harness.Manifest, harness.Services, 2121, CancellationToken.None);
        Assert.NotNull(refusal);
        Assert.Contains("could not be verified", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_config_that_never_appears_keeps_kstuff_lite_out_of_autoload()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v0.9.0");
        harness.ConfigCreation = OnionConfigCreation.Never;
        harness.VoidShell.SetUp([SetupHarness.TitleId]);

        var report = await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);

        Assert.Null(harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.DoesNotContain("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains("local/onionhen", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains(report.Lines, line => line.Status == SetupStatus.Warn && (line.Message.Contains("stays on for this boot", StringComparison.Ordinal) || line.Message.Contains("not confirmed off", StringComparison.Ordinal)));
        KstuffSafety.AssertBoot(harness, report.ExitCode);
    }

    [Fact]
    public async Task Kstuff_already_running_without_a_config_asks_for_a_reboot_and_does_not_wait()
    {
        using var harness = SetupHarness.Fresh().PinOnionHen("v0.9.0");
        harness.Processes.Add("kstuff.elf");
        harness.KstuffCount = 1;
        harness.VoidShell.SetUp([SetupHarness.TitleId]);

        var report = await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:onionhen.elf", harness.Events);
        Assert.DoesNotContain("load:shadowmountplus.elf", harness.Events);
        Assert.Contains("load:voidshell.elf", harness.Events);
        Assert.DoesNotContain(harness.Messages, message => message.StartsWith("Waiting for ShadowMountPlus", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Probe.Posts, post => post.Contains("rescan", StringComparison.Ordinal));
        Assert.Equal(1, harness.Files.ReadCounts.GetValueOrDefault("/data/shadowmount/debug.log"));
        Assert.Contains(report.Lines, line => line.Component == "Launch" && line.Status == SetupStatus.Fail && line.Message.Contains("Reboot the console", StringComparison.Ordinal));
        Assert.Contains(report.Lines, line => line.Component == "ShadowMountPlus install" && line.Message.Contains("is not running", StringComparison.Ordinal));
        Assert.DoesNotContain("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        KstuffSafety.AssertBoot(harness, report.ExitCode);
    }

    [Fact]
    public async Task Update_refuses_kstuff_lite_while_onionhen_may_still_load_its_copy()
    {
        using var harness = await PreparedUpdateConsoleAsync("v0.9.0");
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[app_jailbreak]\nexact_title_ids = PPSA00001\n[kstuff]\nautoload=true\n");
        harness.Processes.Remove("kstuff.elf");
        Stale(harness, "kstuff-lite.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:kstuff-lite.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "kstuff-lite" && line.Message.Contains("bundled kstuff is not confirmed off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_refuses_kstuff_lite_after_v1_upload_while_v09_onionhen_still_runs()
    {
        using var harness = await PreparedUpdateConsoleAsync("v0.9.0");
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[app_jailbreak]\nexact_title_ids = PPSA00001\n[kstuff]\nautoload=true\n");
        harness.Processes.Remove("kstuff.elf");
        harness.PinOnionHen("v1.0.0-beta9");
        Stale(harness, "onionhen.elf");
        Stale(harness, "kstuff-lite.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:kstuff-lite.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "kstuff-lite" && line.Message.Contains("bundled kstuff is not confirmed off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_refuses_onionhen_while_kstuff_is_already_running()
    {
        using var harness = await PreparedUpdateConsoleAsync("v0.9.0");
        await harness.Files.DeleteAsync("/data/OnionHEN/config.ini", CancellationToken.None);
        harness.Processes.Remove("onion_daemon.elf");
        Stale(harness, "onionhen.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:onionhen.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Message.Contains("Reboot the console", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_refuses_legacy_onionhen_while_kstuff_is_already_running()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        harness.PinOnionHen("v0.0.13");
        harness.Processes.Remove("onion_daemon.elf");
        Stale(harness, "onionhen.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.Contains("upload:onionhen.elf", harness.Events);
        Assert.DoesNotContain("load:onionhen.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Message.Contains("always loads its bundled copy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Settings_are_applied_before_an_ftpsrv_handoff()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        harness.Autoload = harness.Autoload with { List = harness.Autoload.List.Replace("!8000", "!1000", StringComparison.Ordinal) };
        Stale(harness, "ftpsrv.elf");
        harness.Pids[31] = "ftpsrv.elf";
        harness.HandoffPid = 88;

        await Update(harness, SafetyCommand.UpdateRestart, settings: true).RunAsync(CancellationToken.None);

        var autoload = harness.Messages.FindIndex(message => message.StartsWith("Enabling autoload", StringComparison.Ordinal));
        var handoff = harness.Messages.FindIndex(message => message.Contains("replace the running copy", StringComparison.Ordinal));
        Assert.True(autoload >= 0 && handoff > autoload);
        Assert.Contains("!8000", harness.Autoload.List, StringComparison.Ordinal);
    }

    private static async Task<SetupHarness> ConsoleAsync(ConsoleState state, bool update, string? onionHenVersion = null)
    {
        if (!update)
        {
            return New(state, onionHenVersion);
        }

        onionHenVersion ??= state is ConsoleState.OnionV09 ? "v0.9.0" : null;
        var harness = New(ConsoleState.Prepared, onionHenVersion);
        await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);
        await SeedPayloadBytesAsync(harness);
        harness.Events.Clear();
        Apply(harness, state);
        return harness;
    }

    private static SetupHarness New(ConsoleState state, string? onionHenVersion = null)
    {
        var harness = state is ConsoleState.Prepared or ConsoleState.OldOnion or ConsoleState.OnionV09
            ? SetupHarness.Prepared("[app_jailbreak]\nexact_title_ids = PPSA00001\n")
            : SetupHarness.Fresh();
        if (state is ConsoleState.OnionV09)
        {
            onionHenVersion ??= "v0.9.0";
        }

        if (onionHenVersion is not null)
        {
            harness.PinOnionHen(onionHenVersion);
        }

        harness.VoidShell.SetUp([SetupHarness.TitleId]);
        Apply(harness, state);
        return harness;
    }

    private static void Apply(SetupHarness harness, ConsoleState state)
    {
        switch (state)
        {
            case ConsoleState.KstuffWithoutConfig:
                harness.Files.DeleteAsync("/data/OnionHEN/config.ini", CancellationToken.None).GetAwaiter().GetResult();
                harness.Processes.Add("kstuff.elf");
                harness.KstuffCount = Math.Max(harness.KstuffCount, 1);
                break;
            case ConsoleState.ConfigAppearsLate:
                harness.Files.DeleteAsync("/data/OnionHEN/config.ini", CancellationToken.None).GetAwaiter().GetResult();
                harness.ConfigCreation = OnionConfigCreation.OnSecondRead;
                break;
            case ConsoleState.ConfigNever:
                harness.Files.DeleteAsync("/data/OnionHEN/config.ini", CancellationToken.None).GetAwaiter().GetResult();
                harness.ConfigCreation = OnionConfigCreation.Never;
                break;
            case ConsoleState.FtpDown:
                harness.Ports.Remove(2121);
                harness.LoadFails.Add("ftpsrv.elf");
                break;
            case ConsoleState.OldOnion:
                var onion = harness.Stored.FirstOrDefault(item => item.FileName == "onionhen.elf");
                if (onion is not null)
                {
                    harness.Stored.Remove(onion);
                    harness.Stored.Add(onion with { Slot = "repo/onionhen@v0.0.13" });
                }
                else
                {
                    harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.0.13", "onionhen", "onionhen.elf", "/data/pldmgr/payloads/onionhen.elf"));
                }

                break;
            case ConsoleState.BootAutoloadRunning:
                harness.AutoloadRuns.Enqueue(new AutoloadRun("countdown", 7, "", 0, 7));
                harness.AutoloadRuns.Enqueue(new AutoloadRun("executing", 0, "local/kstuff-lite", 3, 7));
                harness.AutoloadRuns.Enqueue(new AutoloadRun("done", 0, "", 7, 7));
                harness.OnAutoloadFinished = harness.FinishBootAutoload;
                break;
        }
    }

    [Fact]
    public async Task V1_keeps_kstuff_lite_in_autoload_when_config_never_appears()
    {
        using var harness = SetupHarness.Fresh();
        harness.ConfigCreation = OnionConfigCreation.Never;
        harness.VoidShell.SetUp([SetupHarness.TitleId]);

        var report = await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);

        Assert.Null(harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Contains("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains("local/onionhen", harness.Autoload.List, StringComparison.Ordinal);
        KstuffSafety.AssertBoot(harness, report.ExitCode);
    }

    [Fact]
    public async Task V1_launches_onionhen_while_kstuff_is_running_without_a_config()
    {
        using var harness = SetupHarness.Fresh();
        harness.Processes.Add("kstuff.elf");
        harness.KstuffCount = 1;
        harness.VoidShell.SetUp([SetupHarness.TitleId]);

        var report = await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);

        Assert.Contains("load:onionhen.elf", harness.Events);
        Assert.Contains("load:voidshell.elf", harness.Events);
        Assert.Contains("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains("PPSA99581", harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Equal(0, report.ExitCode);
        KstuffSafety.AssertBoot(harness, report.ExitCode);
    }

    [Fact]
    public async Task V1_update_launches_kstuff_lite_while_onionhen_is_running()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[app_jailbreak]\nexact_title_ids = PPSA00001\n");
        harness.Processes.Remove("kstuff.elf");
        Stale(harness, "kstuff-lite.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.Contains("load:kstuff-lite.elf", harness.Events);
        Assert.DoesNotContain(report.Lines, line => line.Component == "kstuff-lite" && line.Message.Contains("bundled kstuff is not confirmed off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V1_update_launches_onionhen_while_kstuff_is_running_without_config()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        await harness.Files.DeleteAsync("/data/OnionHEN/config.ini", CancellationToken.None);
        harness.Processes.Remove("onion_daemon.elf");
        var local = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Insert(0, new ManagedPayload("repo/onionhen@v0.9.0", "onionhen", "OnionHEN.elf", "/data/pldmgr/payloads/repo/onionhen@v0.9.0/OnionHEN.elf"));
        harness.Files.AddFile("/data/pldmgr/payloads/repo/onionhen@v0.9.0/OnionHEN.elf", "stale repo onionhen"u8.ToArray());
        Assert.Equal(local.Slot, SetupRunner.FindStored(harness.Stored, harness.Manifest.Payloads.Single(payload => payload.Id == "onionhen"))!.Slot);
        Stale(harness, "onionhen.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.Contains("load:onionhen.elf", harness.Events);
        Assert.DoesNotContain(report.Lines, line => line.Component == "OnionHEN" && line.Message.Contains("Reboot the console", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V1_guard_refuses_onionhen_when_kstuff_is_not_running()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        harness.Processes.Remove("kstuff.elf");
        harness.Processes.Remove("kstuff-lite.elf");
        harness.KstuffCount = 0;
        harness.Processes.Remove("onion_daemon.elf");
        Stale(harness, "onionhen.elf");

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:onionhen.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Message.Contains("does not bundle kstuff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unverified_onionhen_elf_still_warns_when_autoload_omits_kstuff_lite()
    {
        using var harness = await PreparedUpdateConsoleAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Files.Unreadable.Add(onion.Path!);
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List
                .Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal)
                .Replace(",local/kstuff-lite,!8000", string.Empty, StringComparison.Ordinal),
        };

        var report = await Update(harness, SafetyCommand.Update).RunAsync(CancellationToken.None);

        Assert.Contains(
            report.Lines,
            line => line.Component == "OnionHEN"
                && line.Message.Contains("Could not verify the stored OnionHEN ELF over FTP", StringComparison.Ordinal)
                && line.Message.Contains("Boot settings are not rewritten", StringComparison.Ordinal));
    }

    private static async Task<SetupHarness> PreparedUpdateConsoleAsync(string? onionHenVersion = null)
    {
        var harness = onionHenVersion is null ? await ConsoleAsync(ConsoleState.Prepared, update: true) : await ConsoleAsync(ConsoleState.Prepared, update: true, onionHenVersion);
        harness.Events.Clear();
        return harness;
    }

    private static async Task SeedPayloadBytesAsync(SetupHarness harness)
    {
        foreach (var payload in harness.Manifest.Payloads)
        {
            var local = await harness.Artifacts.FetchAsync(payload.Url, payload.Sha256, CancellationToken.None);
            var stored = harness.Stored.Single(item => item.FileName == payload.UploadName);
            harness.Files.AddFile(stored.Path!, await File.ReadAllBytesAsync(local));
        }
    }

    private static void Stale(SetupHarness harness, string fileName) =>
        harness.Files.AddFile(harness.Stored.Single(item => item.FileName == fileName).Path!, "old build"u8.ToArray());

    private static UpdateRunner Update(SetupHarness harness, SafetyCommand command, bool settings = false) => new(
        harness.Manifest,
        new UpdateOptions("ps5.test", "ps5lmplus")
        {
            IncludeApps = command == SafetyCommand.UpdateApps,
            IncludeSettings = settings || command == SafetyCommand.UpdateSettings,
            Restart = command == SafetyCommand.UpdateRestart,
            WaitOverride = TimeSpan.FromMilliseconds(2),
        },
        new SetupServices(harness.Manager, harness.Artifacts, harness.Files, harness.Probe, harness.Elfldr, harness.VoidShell, new SetupHarness.FakeUi(harness), TimeProvider.System));
}
