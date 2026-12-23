using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.Tests.Core;

public sealed class ComponentUpdatesTests
{
    private static readonly SetupManifest Manifest = SetupManifest.LoadEmbedded();

    [Fact]
    public void An_older_live_version_is_flagged()
    {
        var live = ComponentUpdates.Live(Manifest, "0.6.0", "1.0.0-nefarius.1");

        Assert.Contains(live, update => update.Id == PayloadDependencies.ManagerId && update.Pinned == Manifest.PayloadManager.Version);
        Assert.Contains(live, update => update.Id == PayloadDependencies.VoidShell && update.Pinned == Manifest.Payloads.Single(payload => payload.Id == PayloadDependencies.VoidShell).Version);
    }

    [Theory]
    [InlineData("0.6.6", "1.4.2")]
    [InlineData("0.6.7", "2.0.0-nefarius.0")]
    [InlineData("v0.6.6", "v1.4.2")]
    [InlineData("0.6.6", "1.4.3")]
    public void An_equal_or_newer_live_version_is_not_flagged(string manager, string voidShell)
    {
        Assert.Empty(ComponentUpdates.Live(Manifest, manager, voidShell));
    }

    [Fact]
    public void Previous_payload_manager_pin_is_flagged_as_outdated()
    {
        var live = ComponentUpdates.Live(Manifest, "0.6.5", "1.4.2");

        var update = Assert.Single(live);
        Assert.Equal(PayloadDependencies.ManagerId, update.Id);
        Assert.Equal("0.6.5 -> 0.6.6", update.Detail);
    }

    [Theory]
    [InlineData("1.3.0")]
    [InlineData("1.4.0")]
    [InlineData("1.4.1")]
    public void Previous_voidshell_pin_is_flagged_as_outdated(string version)
    {
        var live = ComponentUpdates.Live(Manifest, Manifest.PayloadManager.Version, version);

        var update = Assert.Single(live);
        Assert.Equal(PayloadDependencies.VoidShell, update.Id);
        Assert.Equal("v1.4.2", update.Pinned);
        Assert.Equal($"{version} -> v1.4.2", update.Detail);
    }

    [Fact]
    public void The_voidshell_release_is_newer_than_previous_pins()
    {
        Assert.True(SemanticVersion.IsNewer("1.4.2", "1.4.1"));
        Assert.False(SemanticVersion.IsNewer("1.4.1", "1.4.2"));
        Assert.True(SemanticVersion.IsNewer("1.4.2", "1.1.1-nefarius.5"));
    }

    [Fact]
    public void A_missing_semver_gives_no_live_verdict_for_voidshell()
    {
        var live = ComponentUpdates.Live(Manifest, Manifest.PayloadManager.Version, null);

        Assert.Empty(live);
    }

    [Fact]
    public void Hash_and_live_results_are_combined_without_duplicate_ids()
    {
        var live = new[] { new ComponentUpdate("voidshell", "VoidShell", "v1.1.1-nefarius.4", "1.0.0 -> v1.1.1-nefarius.4") };
        var hash = new ComponentUpdateSnapshot(
            [
                new ComponentUpdate("voidshell", "VoidShell", "v1.1.1-nefarius.4", "/data/voidshell/www/index.html differs from the pin"),
                new ComponentUpdate("kstuff-lite", "kstuff-lite", "v1.11", "stored file differs from v1.11"),
            ],
            DateTimeOffset.UnixEpoch,
            false,
            null);

        var merged = ComponentUpdates.Merge(live, hash);

        Assert.Equal(2, merged.Outdated.Count);
        var voidShell = Assert.Single(merged.Outdated, update => update.Id == "voidshell");
        Assert.Contains("1.0.0 ->", voidShell.Detail, StringComparison.Ordinal);
        Assert.Contains("index.html", voidShell.Detail, StringComparison.Ordinal);
        Assert.Contains(merged.Outdated, update => update.Id == "kstuff-lite");
        Assert.Equal(DateTimeOffset.UnixEpoch, merged.HashCheckedAt);
    }

    [Fact]
    public void A_live_payload_manager_version_replaces_a_stale_hash_row()
    {
        var hash = new ComponentUpdateSnapshot(
            [
                new ComponentUpdate(PayloadDependencies.ManagerId, "Payload Manager", "0.6.3", "0.6.0 -> 0.6.3"),
                new ComponentUpdate("kstuff-lite", "kstuff-lite", "v1.11", "stored file differs from v1.11"),
            ],
            DateTimeOffset.UnixEpoch,
            false,
            null);

        var current = ComponentUpdates.Merge([], hash, liveManagerVersion: true);
        var older = ComponentUpdates.Merge(
            [new ComponentUpdate(PayloadDependencies.ManagerId, "Payload Manager", "0.6.3", "0.6.1 -> 0.6.3")],
            hash,
            liveManagerVersion: true);

        Assert.DoesNotContain(current.Outdated, update => update.Id == PayloadDependencies.ManagerId);
        Assert.Contains(current.Outdated, update => update.Id == "kstuff-lite");
        Assert.Equal("0.6.1 -> 0.6.3", Assert.Single(older.Outdated, update => update.Id == PayloadDependencies.ManagerId).Detail);
    }

    [Fact]
    public void A_missing_live_payload_manager_version_keeps_the_hash_row()
    {
        var hash = new ComponentUpdateSnapshot(
            [new ComponentUpdate(PayloadDependencies.ManagerId, "Payload Manager", "0.6.3", "0.6.0 -> 0.6.3")],
            DateTimeOffset.UnixEpoch,
            false,
            null);

        var merged = ComponentUpdates.Merge([], hash);

        Assert.Equal(PayloadDependencies.ManagerId, Assert.Single(merged.Outdated).Id);
    }

    [Fact]
    public void Boot_settings_from_the_hash_snapshot_are_kept()
    {
        var hash = new ComponentUpdateSnapshot([], DateTimeOffset.UnixEpoch, false, null)
        {
            Settings = [new SettingDrift("autoload-delay", "Autoload countdown", "10 s", "The countdown is 3 s.")],
        };

        var merged = ComponentUpdates.Merge([], hash);

        Assert.Equal("autoload-delay", Assert.Single(merged.Settings).Id);
    }

    [Fact]
    public void Boot_setting_warnings_from_the_hash_snapshot_are_kept()
    {
        var hash = new ComponentUpdateSnapshot([], DateTimeOffset.UnixEpoch, false, null)
        {
            Warnings = ["bundled kstuff is not confirmed off."],
        };

        var merged = ComponentUpdates.Merge([], hash);

        Assert.Equal("bundled kstuff is not confirmed off.", Assert.Single(merged.Warnings));
    }
}
