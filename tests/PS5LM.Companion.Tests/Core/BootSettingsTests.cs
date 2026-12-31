using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class BootSettingsTests
{
    private const string ConfigPath = "/data/OnionHEN/config.ini";

    [Fact]
    public async Task A_prepared_console_matches_the_recommendation()
    {
        using var harness = await PreparedAsync();

        var outcome = await Check(harness);

        Assert.Empty(outcome.Drift);
        Assert.Contains(outcome.Lines, line => line.Status == SetupStatus.Ok && (line.Message.Contains("match the recommendation", StringComparison.Ordinal) || line.Message.Contains("does not bundle kstuff", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_reordered_list_is_drift_and_a_foreign_entry_is_not()
    {
        using var harness = await PreparedAsync();
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace(
                "local/elfldr,!6000,local/kstuff-lite,!8000",
                "local/kstuff-lite,!8000,local/elfldr,!6000",
                StringComparison.Ordinal),
        };

        var reordered = await Check(harness);

        Assert.Equal("autoload-order", Assert.Single(reordered.Drift).Id);

        harness.Autoload = new AutoloadConfig(true, harness.Autoload.List + ",!3000,local/mine", harness.Autoload.DelaySeconds, true);
        var withForeign = await Check(harness);

        Assert.Equal(["autoload-order"], withForeign.Drift.Select(item => item.Id).ToArray());
        Assert.DoesNotContain(withForeign.Drift, item => item.Detail.Contains("mine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_short_pause_a_duplicate_and_a_low_countdown_are_separate_findings()
    {
        using var harness = await PreparedAsync();
        harness.Autoload = new AutoloadConfig(
            true,
            harness.Autoload.List.Replace("!8000", "!1000", StringComparison.Ordinal) + ",!3000,local/kstuff",
            3,
            true);

        var outcome = await Check(harness);

        Assert.Contains(outcome.Drift, item => item.Id == "autoload-pause" && item.Detail.Contains("1000 ms", StringComparison.Ordinal));
        Assert.Contains(outcome.Drift, item => item.Id == "autoload-duplicate" && item.Detail.Contains("kstuff", StringComparison.Ordinal));
        Assert.Contains(outcome.Drift, item => item.Id == "autoload-delay" && item.Recommended == "10 s");
    }

    [Fact]
    public async Task An_unreported_countdown_is_not_drift()
    {
        using var harness = await PreparedAsync();
        harness.Autoload = harness.Autoload with { DelaySeconds = 0, DelayReported = false };

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "autoload-delay");
    }

    [Fact]
    public async Task Bundled_kstuff_left_on_is_drift()
    {
        using var harness = await PreparedAsync("v0.9.0");
        harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath)!.Replace("autoload=false", "autoload=true", StringComparison.Ordinal));

        var outcome = await Check(harness);

        Assert.Equal("onionhen-kstuff", Assert.Single(outcome.Drift).Id);
    }

    [Fact]
    public async Task A_missing_config_is_pending_and_kstuff_lite_in_the_list_is_drift()
    {
        using var harness = await PreparedAsync("v0.9.0");
        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);

        var withKstuff = await Check(harness);

        Assert.DoesNotContain(withKstuff.Drift, item => item.Id == "onionhen-kstuff");
        Assert.Contains(withKstuff.Drift, item => item.Id == "autoload-kstuff" && item.Detail.Contains("two kstuffs", StringComparison.Ordinal));
        Assert.Contains(withKstuff.Lines, line => line.Status == SetupStatus.Warn && line.Message.Contains("pending", StringComparison.Ordinal));

        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };
        var without = await Check(harness);

        Assert.DoesNotContain(without.Drift, item => item.Id is "autoload-kstuff" or "onionhen-kstuff");
        Assert.Contains(without.Lines, line => line.Message.Contains("pending", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_config_keeps_kstuff_lite_when_no_onionhen_is_stored()
    {
        using var harness = await PreparedAsync();
        harness.Stored.RemoveAll(item => item.FileName == "onionhen.elf");
        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List
                .Replace("local/onionhen,!25000,", string.Empty, StringComparison.Ordinal)
                .Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "autoload-kstuff");
        Assert.DoesNotContain(outcome.Lines, line => line.Message.Contains("not confirmed off", StringComparison.Ordinal));
        Assert.Contains(outcome.Drift, item => item.Id == "autoload-order" && item.Detail.Contains("kstuff-lite", StringComparison.Ordinal));

        var lines = new List<string>();
        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, message) => lines.Add(message),
            CancellationToken.None);
        await BootSettings.ApplyAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None);

        Assert.Equal(KstuffAutoload.Include, decision);
        Assert.Empty(lines);
        Assert.Contains("local/kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.DoesNotContain("local/onionhen", harness.Autoload.List, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unverified_onionhen_with_readable_config_edits_nothing_and_preserves_autoload()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "local/onionhen", Path = null });
        harness.Files.AddFile(ConfigPath, "[kstuff]\nautoload = true\n");
        harness.Files.Writes.Clear();
        var listBefore = harness.Autoload.List;
        var messages = new List<string>();

        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, message) => messages.Add(message),
            CancellationToken.None);

        Assert.Equal(KstuffAutoload.Preserve, decision);
        Assert.Contains("autoload = true", harness.Files.Text(ConfigPath), StringComparison.Ordinal);
        Assert.Empty(harness.Files.Writes);
        Assert.Contains(messages, message => message.Contains("unverified", StringComparison.Ordinal));

        await BootSettings.ApplyAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None);

        Assert.Contains("autoload = true", harness.Files.Text(ConfigPath), StringComparison.Ordinal);
        Assert.Equal(listBefore, harness.Autoload.List);
    }
    [Fact]
    public async Task An_unverified_onionhen_without_config_preserves_autoload()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "local/onionhen", Path = null });
        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);

        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None);

        Assert.Equal(KstuffAutoload.Preserve, decision);
    }

    [Fact]
    public async Task An_unverified_onionhen_does_not_even_read_config_ini()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "local/onionhen", Path = null });
        harness.Files.AddFile(ConfigPath, "[kstuff]\nautoload = true\n");
        harness.Files.ReadCounts.Clear();
        harness.Files.Writes.Clear();

        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None,
            OnionHenKstuffMode.Unverified);

        Assert.Equal(KstuffAutoload.Preserve, decision);
        Assert.False(harness.Files.ReadCounts.ContainsKey(ConfigPath));
        Assert.Empty(harness.Files.Writes);
    }
    [Fact]
    public async Task An_unverified_onionhen_preserves_autoload_when_ftp_is_closed()
    {
        using var harness = await PreparedAsync();
        harness.Ports.Remove(2121);

        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None,
            OnionHenKstuffMode.Unverified);

        Assert.Equal(KstuffAutoload.Preserve, decision);
    }

    [Fact]
    public async Task An_unverified_onionhen_preserves_autoload_when_config_cannot_be_read()
    {
        using var harness = await PreparedAsync();
        harness.Files.Unreadable.Add(ConfigPath);

        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None,
            OnionHenKstuffMode.Unverified);

        Assert.Equal(KstuffAutoload.Preserve, decision);
    }

    [Fact]
    public async Task An_unprepared_console_has_no_findings()
    {
        using var harness = new SetupHarness();
        harness.Autoload = new AutoloadConfig(false, "local/something", 1, true);

        var outcome = await Check(harness);

        Assert.Empty(outcome.Drift);
        Assert.Empty(outcome.Lines);
    }

    [Fact]
    public async Task An_older_payload_manager_is_not_flagged_for_the_countdown()
    {
        using var harness = await PreparedAsync();
        harness.Version = "0.5.1";
        harness.Autoload = new AutoloadConfig(false, "local/mine", 1, true);

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id.StartsWith("autoload", StringComparison.Ordinal));
        Assert.Contains(outcome.Lines, line => line.Message.Contains("older than 0.6.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_older_onionhen_is_not_flagged_and_apply_does_not_edit_it()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(new ManagedPayload("repo/onionhen@v0.0.13", "onionhen", onion.FileName, onion.Path));
        harness.Files.AddFile(onion.Path!, "stale onionhen"u8.ToArray());
        var config = "[app_jailbreak]\nexact_title_ids = PPSA00001\n";
        harness.Files.AddFile(ConfigPath, config);
        await harness.Files.DeleteAsync("/data/OnionHEN/no_kstuff", CancellationToken.None);

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "onionhen-kstuff");
        Assert.Contains(outcome.Lines, line => line.Message.Contains("v0.0.13", StringComparison.Ordinal));

        var lines = new List<string>();
        var resolved = Resolved(harness);
        await BootSettings.ApplyKstuffAsync(harness.Manifest, resolved, Services(harness), 2121, new OnionConfigSession(), (_, _, message) => lines.Add(message), CancellationToken.None);

        Assert.Equal(config, harness.Files.Text(ConfigPath));
        Assert.Null(harness.Files.Text("/data/OnionHEN/no_kstuff"));
        Assert.Contains(lines, line => line.Contains("left unchanged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unverified_onionhen_does_not_flag_missing_kstuff_lite_in_autoload()
    {
        using var harness = await PreparedAsync("v0.9.0");
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "repo/onionhen@v0.9.0" });
        harness.Files.Unreadable.Add(onion.Path!);
        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List
                .Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal)
                .Replace(",local/kstuff-lite,!8000", string.Empty, StringComparison.Ordinal),
        };

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "autoload-order" && item.Detail.Contains("kstuff-lite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unreadable_onionhen_elf_preserves_autoload_even_with_a_v090_slot()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "repo/onionhen@v0.9.0" });
        harness.Files.Unreadable.Add(onion.Path!);
        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);
        var before = new AutoloadConfig(true, "local/mine,!1000,local/kstuff-lite,!8000,local/onionhen,!25000", 1, true);
        harness.Autoload = before;
        var backup = harness.Files.Text(ConfigPath + ".bak");

        var outcome = await Check(harness);
        Assert.DoesNotContain(outcome.Drift, item => item.Id == "autoload-kstuff");
        Assert.Contains(outcome.Lines, line => line.Message.Contains("both enabled while the stored ELF could not be verified", StringComparison.Ordinal));

        var lines = new List<string>();
        var decision = await BootSettings.ApplyKstuffAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, message) => lines.Add(message),
            CancellationToken.None);
        var autoload = new List<(string Component, SetupStatus Status, string Message)>();
        await BootSettings.ApplyAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (component, status, message) => autoload.Add((component, status, message)),
            CancellationToken.None);

        Assert.Equal(KstuffAutoload.Preserve, decision);
        Assert.Contains(lines, line => line.Contains("unverified", StringComparison.Ordinal));
        Assert.Contains(autoload, line => line.Component == "Autoload" && line.Status == SetupStatus.Warn && line.Message.Contains("left unchanged", StringComparison.Ordinal));
        Assert.Equal(before, harness.Autoload);
        Assert.Null(harness.Files.Text(ConfigPath));
        Assert.True(string.IsNullOrEmpty(harness.Files.Text("/data/OnionHEN/no_kstuff")));
        Assert.Equal(backup, harness.Files.Text(ConfigPath + ".bak"));
    }

    [Fact]
    public async Task A_verified_v1_onionhen_still_enables_autoload()
    {
        using var harness = await PreparedAsync();
        harness.Autoload = new AutoloadConfig(false, "local/mine", 1, true);

        await BootSettings.ApplyAsync(
            harness.Manifest,
            Resolved(harness),
            Services(harness),
            2121,
            new OnionConfigSession(),
            (_, _, _) => { },
            CancellationToken.None);

        Assert.True(harness.Autoload.Enabled);
        Assert.Contains("local/kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains("local/onionhen", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Equal(SetupRunner.MinimumAutoloadDelaySeconds, harness.Autoload.DelaySeconds);
    }

    [Fact]
    public async Task Apply_is_idempotent_and_keeps_a_foreign_entry()
    {
        using var harness = await PreparedAsync("v0.9.0");
        harness.Autoload = new AutoloadConfig(true, harness.Autoload.List.Replace("!8000", "!1000", StringComparison.Ordinal) + ",!3000,local/mine", 4, true);
        var lines = new List<(string Component, SetupStatus Status, string Message)>();
        var resolved = Resolved(harness);

        await BootSettings.ApplyAutoloadAsync(resolved, Services(harness), (component, status, message) => lines.Add((component, status, message)), CancellationToken.None);
        var list = harness.Autoload.List;
        var bak = harness.Files.Text("/data/OnionHEN/config.ini.bak");
        await BootSettings.ApplyAutoloadAsync(resolved, Services(harness), (component, status, message) => lines.Add((component, status, message)), CancellationToken.None);
        await BootSettings.ApplyKstuffAsync(harness.Manifest, resolved, Services(harness), 2121, new OnionConfigSession(), (_, _, _) => { }, CancellationToken.None);

        Assert.Contains("local/mine", list, StringComparison.Ordinal);
        Assert.Contains("!8000", list, StringComparison.Ordinal);
        Assert.Equal(SetupRunner.MinimumAutoloadDelaySeconds, harness.Autoload.DelaySeconds);
        Assert.Equal(list, harness.Autoload.List);
        Assert.Equal(bak, harness.Files.Text("/data/OnionHEN/config.ini.bak"));
        Assert.Contains("[kstuff]\nautoload=false\n", harness.Files.Text(ConfigPath));
    }

    [Fact]
    public async Task Apply_does_not_save_a_list_that_still_names_two_kstuffs()
    {
        using var harness = await PreparedAsync();
        var list = harness.Autoload.List + ",!3000,local/kstuff";
        harness.Autoload = new AutoloadConfig(true, list, 4, true);
        var lines = new List<(string Component, SetupStatus Status, string Message)>();

        await BootSettings.ApplyAutoloadAsync(Resolved(harness), Services(harness), (component, status, message) => lines.Add((component, status, message)), CancellationToken.None);

        Assert.Equal(list, harness.Autoload.List);
        Assert.Equal(4, harness.Autoload.DelaySeconds);
        Assert.Contains(lines, line => line.Status == SetupStatus.Warn && line.Message.Contains("Remove the extra entries", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_does_not_flag_bundled_kstuff_when_kstuff_lite_is_not_stored()
    {
        using var harness = await PreparedAsync();
        harness.Stored.RemoveAll(item => item.FileName == "kstuff-lite.elf");
        harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath)!.Replace("autoload=false", "autoload=true", StringComparison.Ordinal));

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "onionhen-kstuff");
        Assert.DoesNotContain(outcome.Lines, line => line.Message.Contains("bundled kstuff", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void A_transfer_or_a_model_load_blocks_a_fix(bool transfer, bool loading, bool command)
    {
        var status = CompanionStatus.Initial with
        {
            Lifecycle = loading ? CompanionLifecycle.Loading : CompanionLifecycle.Ready,
            CommandPending = command,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

        Assert.Equal(transfer || loading || command, BootSettings.IsBusy(status, transfer));
    }

    [Fact]
    public async Task V1_does_not_flag_bundled_kstuff_or_a_missing_config()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath) + "[kstuff]\nautoload=true\n");

        var withSwitchOn = await Check(harness);

        Assert.DoesNotContain(withSwitchOn.Drift, item => item.Id == "onionhen-kstuff");
        Assert.Contains(withSwitchOn.Lines, line => line.Message.Contains("does not bundle kstuff", StringComparison.Ordinal));
        Assert.Contains("local/kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);

        await harness.Files.DeleteAsync(ConfigPath, CancellationToken.None);
        var missing = await Check(harness);

        Assert.DoesNotContain(missing.Drift, item => item.Id is "onionhen-kstuff" or "autoload-kstuff");
        Assert.DoesNotContain(missing.Lines, line => line.Message.Contains("pending", StringComparison.Ordinal));
        Assert.Contains("local/kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unupdated_local_onionhen_still_enforces_the_bundled_switch()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Files.AddFile(onion.Path!, "stale onionhen"u8.ToArray());
        harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath)!.Replace("autoload=false", "autoload=true", StringComparison.OrdinalIgnoreCase));
        if (!harness.Files.Text(ConfigPath)!.Contains("[kstuff]", StringComparison.Ordinal))
        {
            harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath) + "[kstuff]\nautoload=true\n");
        }

        var outcome = await Check(harness);

        Assert.Equal("onionhen-kstuff", Assert.Single(outcome.Drift).Id);
    }

    [Fact]
    public async Task Repo_slot_v090_still_enforces_the_bundled_switch()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "repo/onionhen@v0.9.0" });
        harness.Files.AddFile(onion.Path!, "stale onionhen"u8.ToArray());
        harness.Files.AddFile(ConfigPath, harness.Files.Text(ConfigPath) + "[kstuff]\nautoload=true\n");

        var outcome = await Check(harness);

        Assert.Equal("onionhen-kstuff", Assert.Single(outcome.Drift).Id);
    }

    [Theory]
    [InlineData("1b9d2714729440f52a9e637f626027fa3ccfc8f3ebd56c723095ad4d6b31b922", "repo/onionhen@v0.9.0")] // v1.0.0-beta2
    [InlineData("7a3dcbaef129e78a1bac3a5b7044ba8ff1fcb03a1e762a00ef32ab5a638e993b", "repo/onionhen@v0.9.0")] // v1.0.0-beta7
    [InlineData("f2d4877d42f0a8ecb5595772eea76ecc415da4a71084e89151d745adf32c5515", "local/onionhen")] // v1.0.0-beta9
    [InlineData("f2d4877d42f0a8ecb5595772eea76ecc415da4a71084e89151d745adf32c5515", "repo/onionhen@v0.9.0")] // v1.0.0-beta9
    [InlineData("5da49a32c9b555e075834224e10ef788bf6b8fb0978ddb7dac501795b2b0f44b", "local/onionhen")] // v1.0.0-beta10
    [InlineData("5da49a32c9b555e075834224e10ef788bf6b8fb0978ddb7dac501795b2b0f44b", "repo/onionhen@v0.9.0")] // v1.0.0-beta10
    public void A_prior_v1_pin_sha_stays_external_when_the_manifest_moves(string priorPin, string slot)
    {
        var manifest = SetupManifest.LoadEmbedded();
        var pinSha = manifest.Payloads.Single(payload => payload.Id == "onionhen").Sha256;

        Assert.NotEqual(pinSha, priorPin);
        Assert.Equal(
            OnionHenKstuffMode.ExternalRequired,
            BootSettings.ClassifyStoredOnionHenFromSignals(priorPin, pinSha, slot, manifest, hasStoredOnion: true));
    }

    [Fact]
    public void An_unreadable_stored_elf_stays_unverified_even_with_a_v090_slot()
    {
        var manifest = SetupManifest.LoadEmbedded();
        var pinSha = manifest.Payloads.Single(payload => payload.Id == "onionhen").Sha256;

        Assert.Equal(
            OnionHenKstuffMode.Unverified,
            BootSettings.ClassifyStoredOnionHenFromSignals(null, pinSha, "repo/onionhen@v0.9.0", manifest, hasStoredOnion: true));
    }

    [Fact]
    public async Task An_unversioned_stale_elf_without_a_prior_pin_sha_stays_v09()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Manifest = SetupManifest.LoadEmbedded();
        harness.Files.AddFile(onion.Path!, "stale onionhen"u8.ToArray());

        var mode = await BootSettings.ResolveOnionHenKstuffModeAsync(
            harness.Manifest,
            onion,
            Services(harness),
            2121,
            CancellationToken.None);

        Assert.Equal(OnionHenKstuffMode.BundledConfigurable, mode);
    }

    [Fact]
    public async Task A_stale_repo_slot_whose_elf_matches_the_pin_follows_the_pin()
    {
        using var harness = await PreparedAsync();
        var onion = harness.Stored.Single(item => item.FileName == "onionhen.elf");
        harness.Stored.Remove(onion);
        harness.Stored.Add(onion with { Slot = "repo/onionhen@v0.9.0" });

        var outcome = await Check(harness);

        Assert.DoesNotContain(outcome.Drift, item => item.Id == "onionhen-kstuff");
        Assert.Contains(outcome.Lines, line => line.Message.Contains("does not bundle kstuff", StringComparison.Ordinal));
    }

    private static async Task<SetupHarness> PreparedAsync(string? onionHenVersion = null)
    {
        var harness = new SetupHarness();
        if (onionHenVersion is not null)
        {
            harness.PinOnionHen(onionHenVersion);
        }

        harness.VoidShell.SetUp([SetupHarness.TitleId]);
        harness.Files.AddFile(ConfigPath, "[general]\nx=1\n[app_jailbreak]\nexact_title_ids = PPSA00001\n");
        await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);
        harness.Events.Clear();
        return harness;
    }

    private static Task<BootSettingsOutcome> Check(SetupHarness harness) =>
        BootSettings.CheckAsync(harness.Manifest, Services(harness), 2121, CancellationToken.None);

    private static SetupServices Services(SetupHarness harness) => new(
        harness.Manager,
        harness.Artifacts,
        harness.Files,
        harness.Probe,
        harness.Elfldr,
        harness.VoidShell,
        new SetupHarness.FakeUi(harness),
        TimeProvider.System);

    private static List<(ManifestPayload Payload, ManagedPayload Stored)> Resolved(SetupHarness harness)
    {
        var resolved = new List<(ManifestPayload, ManagedPayload)>();
        foreach (var payload in harness.Manifest.Payloads)
        {
            if (SetupRunner.FindStored(harness.Stored, payload) is { } stored)
            {
                resolved.Add((payload, stored));
            }
        }

        return resolved;
    }
}
