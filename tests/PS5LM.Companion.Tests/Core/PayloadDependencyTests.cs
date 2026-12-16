using Microsoft.Extensions.Time.Testing;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class PayloadDependencyTests
{
    private static readonly InstalledPayload EtaHen = new(PayloadDependencies.EtaHen, "repo/etahen@abc", "etaHEN");
    private static readonly InstalledPayload Kstuff = new(PayloadDependencies.KstuffLite, "repo/kstuff-lite@abcdef12", "kstuff-lite");

    [Fact]
    public void The_manager_address_defaults_to_port_8084_and_an_override_is_kept()
    {
        Assert.Equal("http://192.168.30.187:8084/", new PS5Options { Host = "192.168.30.187" }.PayloadManagerBaseAddress().AbsoluteUri);
        Assert.Equal("https://mgr.example:9/base/", new PS5Options { Host = "ps5", PayloadManagerUrl = "https://mgr.example:9/base" }.PayloadManagerBaseAddress().AbsoluteUri);
    }

    [Fact]
    public void VoidShell_is_required_and_only_its_own_api_makes_it_healthy()
    {
        var pending = Row(PayloadDependencies.Evaluate(PayloadCatalogSnapshot.NotChecked, false, false, false, 9021), PayloadDependencies.VoidShell);
        var down = Row(PayloadDependencies.Evaluate(PayloadCatalogSnapshot.NotChecked, false, false, false, 9021, false, "down"), PayloadDependencies.VoidShell);
        var up = Row(PayloadDependencies.Evaluate(PayloadCatalogSnapshot.NotChecked, false, false, false, 9021, true, "VoidShell is answering (V1.1)."), PayloadDependencies.VoidShell);

        Assert.Equal(DependencyRequirement.Required, pending.Requirement);
        Assert.Equal(DependencyHealth.Unavailable, pending.Health);
        Assert.Equal("Not checked yet.", pending.Message);
        Assert.False(pending.CanLaunch);
        Assert.Equal(DependencyHealth.Unknown, down.Health);
        Assert.Equal(DependencyPresence.Unknown, down.Presence);
        Assert.Equal("down", down.Message);
        Assert.Equal(DependencyHealth.Verified, up.Health);
        Assert.Equal(DependencyPresence.Installed, up.Presence);
        Assert.False(up.CanLaunch);
    }

    [Fact]
    public void An_unchecked_catalog_does_not_invent_installation_or_health()
    {
        var rows = PayloadDependencies.Evaluate(PayloadCatalogSnapshot.NotChecked, false, false, false, 9021);

        Assert.All(rows, row => Assert.Equal("Not checked yet.", row.Message));
        Assert.All(rows, row => Assert.False(row.CanLaunch));
        Assert.Equal(DependencyPresence.Bundled, rows.Single(row => row.Id == PayloadDependencies.Exporter).Presence);
    }

    [Fact]
    public void A_missing_manager_leaves_unprobeable_payloads_unavailable_and_open_ports_verified()
    {
        var rows = PayloadDependencies.Evaluate(PayloadCatalogSnapshot.Unreachable("down"), true, true, true, 9021);

        Assert.Equal(DependencyHealth.Unavailable, Row(rows, PayloadDependencies.KstuffLite).Health);
        Assert.Equal(DependencyPresence.Unknown, Row(rows, PayloadDependencies.EtaHen).Presence);
        Assert.Equal(DependencyHealth.Verified, Row(rows, PayloadDependencies.FtpSrv).Health);
        Assert.Equal(DependencyHealth.Verified, Row(rows, PayloadDependencies.Exporter).Health);
        Assert.Equal(DependencyHealth.Verified, Row(rows, PayloadDependencies.Elfldr).Health);
        Assert.False(Row(rows, PayloadDependencies.Elfldr).CanLaunch);
    }

    [Fact]
    public void A_missing_payload_is_not_launchable()
    {
        var rows = PayloadDependencies.Evaluate(Available(), false, false, false, 9021);

        var eta = Row(rows, PayloadDependencies.EtaHen);
        Assert.Equal(DependencyPresence.NotInstalled, eta.Presence);
        Assert.Contains("not installed", eta.Message, StringComparison.Ordinal);
        Assert.False(eta.CanLaunch);
    }

    [Fact]
    public void A_recorded_launch_stays_unverified_when_nothing_can_probe_the_payload()
    {
        var recorded = new PayloadCatalogSnapshot(true, true, null, [Kstuff], new HashSet<string> { Kstuff.Slot });

        var row = Row(PayloadDependencies.Evaluate(recorded, false, false, false, 9021), PayloadDependencies.KstuffLite);

        Assert.Equal(DependencyHealth.LaunchRecorded, row.Health);
        Assert.Contains("still active", row.Message, StringComparison.Ordinal);
        Assert.True(row.CanLaunch);
    }

    [Fact]
    public void A_running_process_verifies_a_payload_even_outside_payload_manager()
    {
        var catalog = new PayloadCatalogSnapshot(true, true, null, [], new HashSet<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "KStuff.elf", "shadowmountplus.elf" });

        var rows = PayloadDependencies.Evaluate(catalog, false, false, false, 9021);

        var kstuff = Row(rows, PayloadDependencies.KstuffLite);
        Assert.Equal(DependencyHealth.Verified, kstuff.Health);
        Assert.Equal(DependencyPresence.Installed, kstuff.Presence);
        Assert.Contains("outside Payload Manager", kstuff.Message, StringComparison.Ordinal);
        Assert.Equal(DependencyHealth.Verified, Row(rows, PayloadDependencies.ShadowMountPlus).Health);
        Assert.Equal(DependencyPresence.NotInstalled, Row(rows, PayloadDependencies.EtaHen).Presence);
    }

    [Fact]
    public void A_service_answering_on_its_port_is_present_even_when_payload_manager_does_not_list_it()
    {
        var rows = PayloadDependencies.Evaluate(Available(), true, false, true, 9021);

        Assert.Equal(DependencyPresence.Installed, Row(rows, PayloadDependencies.FtpSrv).Presence);
        Assert.Equal(DependencyPresence.Installed, Row(rows, PayloadDependencies.Elfldr).Presence);
    }

    [Fact]
    public async Task OnionHen_satisfies_the_etaHEN_dependency_and_launches_by_its_own_slot()
    {
        var onion = new InstalledPayload(PayloadDependencies.OnionHen, "repo/onionhen@abc", "onionHEN");
        var running = new PayloadCatalogSnapshot(true, true, null, [onion], new HashSet<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "onion_daemon.elf" });

        var row = Row(PayloadDependencies.Evaluate(running, false, false, false, 9021), PayloadDependencies.EtaHen);
        var (service, launcher, _) = Harness(Available(onion), listening: true);
        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(DependencyPresence.Installed, row.Presence);
        Assert.Equal(DependencyHealth.Verified, row.Health);
        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        Assert.Equal(["repo/onionhen@abc"], launcher.Launched);
    }

    [Fact]
    public void An_installed_payload_without_a_process_is_not_running_when_the_list_was_read()
    {
        var catalog = new PayloadCatalogSnapshot(true, true, null, [Kstuff], new HashSet<string> { Kstuff.Slot }, new HashSet<string>());

        var row = Row(PayloadDependencies.Evaluate(catalog, false, false, false, 9021), PayloadDependencies.KstuffLite);

        Assert.Equal(DependencyHealth.NotRunning, row.Health);
        Assert.Contains("kstuff.elf", row.Message, StringComparison.Ordinal);
        Assert.True(row.CanLaunch);
    }

    [Fact]
    public void Port_checks_outrank_a_recorded_launch_and_elfldr_is_never_offered()
    {
        var recorded = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [new InstalledPayload(PayloadDependencies.FtpSrv, "repo/ftpsrv@1", "ftpsrv"), new InstalledPayload(PayloadDependencies.Elfldr, "repo/elfldr@1", "elfldr")],
            new HashSet<string> { "repo/ftpsrv@1", "repo/elfldr@1" });

        var rows = PayloadDependencies.Evaluate(recorded, false, false, false, 9021);

        Assert.Equal(DependencyHealth.Unknown, Row(rows, PayloadDependencies.FtpSrv).Health);
        Assert.Contains("not answering", Row(rows, PayloadDependencies.FtpSrv).Message, StringComparison.Ordinal);
        var elfldr = Row(rows, PayloadDependencies.Elfldr);
        Assert.False(elfldr.CanLaunch);
        Assert.Contains("cannot start elfldr itself", elfldr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_status_service_publishes_verified_ports_and_the_manager_failure()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero));
        var catalog = new FakePayloadCatalog { Snapshot = PayloadCatalogSnapshot.Unreachable("down") };
        var service = new CompanionStatusService(
            new PS5Options { Host = "ps5" },
            ConsoleFixtures.PS5LMInstalled(),
            new FakeLlamaProbe(),
            new FakeSensorProbe { Sensors = new ConsoleSensors(1, 1, 1, 1, []) },
            catalog,
            new FakeElfldrProbe { Listening = true },
            new LoadTracker(time),
            time);

        var status = await service.RefreshAsync(CancellationToken.None);

        Assert.False(status.PayloadManagerAvailable);
        Assert.Equal("down", status.PayloadManagerMessage);
        Assert.Equal(DependencyHealth.Verified, Row(status.Dependencies, PayloadDependencies.FtpSrv).Health);
        Assert.Equal(DependencyHealth.Verified, Row(status.Dependencies, PayloadDependencies.Exporter).Health);
        Assert.Equal(DependencyHealth.Verified, Row(status.Dependencies, PayloadDependencies.Elfldr).Health);
    }

    [Fact]
    public async Task Launch_uses_the_installed_slot_and_refreshes_status()
    {
        var (service, launcher, store) = Harness(Available(EtaHen), listening: true);

        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        Assert.Contains("hand-off", result.Message, StringComparison.Ordinal);
        Assert.Equal(["repo/etahen@abc"], launcher.Launched);
        Assert.True(store.Current.PayloadManagerAvailable);
    }

    [Fact]
    public async Task A_second_launch_is_refused_while_the_first_is_running()
    {
        var launcher = new FakePayloadLauncher
        {
            Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var service = Harness(Available(EtaHen), listening: true, launcher).Service;

        var first = service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);
        await launcher.Entered!.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);
        launcher.Release!.TrySetResult();
        var done = await first.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(OperationOutcome.Conflict, second.Outcome);
        Assert.Equal(OperationOutcome.Accepted, done.Outcome);
        Assert.Equal(["repo/etahen@abc"], launcher.Launched);
    }

    [Theory]
    [InlineData(PayloadDependencies.Elfldr)]
    [InlineData(PayloadDependencies.Exporter)]
    [InlineData(PayloadDependencies.ManagerId)]
    public async Task Elfldr_the_bundled_exporter_and_the_manager_are_refused(string id)
    {
        var (service, launcher, _) = Harness(Available(EtaHen), listening: true);

        var result = await service.LaunchAsync(id, CancellationToken.None);

        Assert.Equal(OperationOutcome.Invalid, result.Outcome);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public async Task VoidShell_is_launchable_when_installed_in_payload_manager_and_not_answering()
    {
        var voidShell = new InstalledPayload(PayloadDependencies.VoidShell, "local/voidshell", "voidshell");
        var down = Row(PayloadDependencies.Evaluate(Available(voidShell), false, false, true, 9021, false, "down"), PayloadDependencies.VoidShell);
        var up = Row(PayloadDependencies.Evaluate(Available(voidShell), false, false, true, 9021, true, "VoidShell is answering (V1.1)."), PayloadDependencies.VoidShell);

        Assert.Equal(DependencyPresence.Installed, down.Presence);
        Assert.Equal(DependencyHealth.Unknown, down.Health);
        Assert.True(down.CanLaunch);
        Assert.False(up.CanLaunch);

        var (service, launcher, _) = Harness(Available(voidShell), listening: true);
        var result = await service.LaunchAsync(PayloadDependencies.VoidShell, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        Assert.Equal(["local/voidshell"], launcher.Launched);
    }

    [Fact]
    public async Task Local_slots_are_preferred_over_repo_slots_for_status_and_launch()
    {
        var repoOnion = new InstalledPayload(PayloadDependencies.OnionHen, "repo/onionhen@e8cce5d1", "onionHEN");
        var localOnion = new InstalledPayload(PayloadDependencies.OnionHen, "local/onionhen", "onionhen");
        var snapshot = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [repoOnion, localOnion],
            new HashSet<string> { repoOnion.Slot },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var row = Row(PayloadDependencies.Evaluate(snapshot, false, false, true, 9021), PayloadDependencies.EtaHen);
        Assert.Equal(DependencyPresence.Installed, row.Presence);
        Assert.Equal(DependencyHealth.NotRunning, row.Health);
        Assert.True(row.CanLaunch);

        var (service, launcher, _) = Harness(snapshot, listening: true);
        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, result.Outcome);
        Assert.Equal(["local/onionhen"], launcher.Launched);
    }

    [Fact]
    public void Verified_running_payloads_are_not_offered_for_launch()
    {
        var installed = new InstalledPayload[]
        {
            new(PayloadDependencies.KstuffLite, "local/kstuff-lite", "kstuff-lite"),
            new(PayloadDependencies.OnionHen, "local/onionhen", "onionhen"),
            new(PayloadDependencies.ShadowMountPlus, "local/shadowmountplus", "shadowmountplus"),
            new(PayloadDependencies.FtpSrv, "local/ftpsrv", "ftpsrv"),
        };
        var running = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            installed,
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf", "onion_daemon.elf", "shadowmountplus.elf" });
        var stopped = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            installed,
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var runningRows = PayloadDependencies.Evaluate(running, ftpReachable: true, exporterReachable: false, elfldrListening: true, 9021);
        var stoppedRows = PayloadDependencies.Evaluate(stopped, ftpReachable: false, exporterReachable: false, elfldrListening: true, 9021);

        Assert.False(Row(runningRows, PayloadDependencies.KstuffLite).CanLaunch);
        Assert.False(Row(runningRows, PayloadDependencies.EtaHen).CanLaunch);
        Assert.False(Row(runningRows, PayloadDependencies.ShadowMountPlus).CanLaunch);
        Assert.False(Row(runningRows, PayloadDependencies.FtpSrv).CanLaunch);

        Assert.True(Row(stoppedRows, PayloadDependencies.KstuffLite).CanLaunch);
        Assert.True(Row(stoppedRows, PayloadDependencies.EtaHen).CanLaunch);
        Assert.True(Row(stoppedRows, PayloadDependencies.ShadowMountPlus).CanLaunch);
        Assert.True(Row(stoppedRows, PayloadDependencies.FtpSrv).CanLaunch);
    }

    [Fact]
    public async Task Launch_refuses_kstuff_and_hen_when_already_running()
    {
        var kstuff = new InstalledPayload(PayloadDependencies.KstuffLite, "local/kstuff-lite", "kstuff-lite");
        var onion = new InstalledPayload(PayloadDependencies.OnionHen, "local/onionhen", "onionhen");
        var running = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [kstuff, onion],
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf", "onion_daemon.elf" });

        var (service, launcher, _) = Harness(running, listening: true);

        var kstuffResult = await service.LaunchAsync(PayloadDependencies.KstuffLite, CancellationToken.None);
        var onionResult = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, kstuffResult.Outcome);
        Assert.Contains("panics the kernel", kstuffResult.Message, StringComparison.Ordinal);
        Assert.Equal(OperationOutcome.Conflict, onionResult.Outcome);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public async Task Launch_enforces_KstuffGuard_for_onionhen_when_manifest_and_services_are_wired()
    {
        using var setup = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta7");
        var onionPath = BootSettings.PayloadStorageRoot + "local/onionhen/onionhen.elf";
        var onionPin = setup.Manifest.Payloads.Single(payload => payload.Id == PayloadDependencies.OnionHen);
        setup.Stored.Add(new ManagedPayload("local/onionhen", null, "onionhen.elf", onionPath));
        setup.Files.AddFile(onionPath, SetupHarness.DummyElf(onionPin.UploadName));
        setup.Ports.Add(2121);
        setup.Processes.Remove("kstuff.elf");
        setup.Processes.Remove("kstuff-lite.elf");

        var localOnion = new InstalledPayload(PayloadDependencies.OnionHen, "local/onionhen", "onionhen");
        var withoutKstuff = new PayloadCatalogSnapshot(true, true, null, [localOnion], new HashSet<string>(), new HashSet<string>());
        var (blockedService, blockedLauncher, _) = Harness(withoutKstuff, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var blocked = await blockedService.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, blocked.Outcome);
        Assert.Contains("Load kstuff-lite first", blocked.Message, StringComparison.Ordinal);
        Assert.Empty(blockedLauncher.Launched);

        setup.Processes.Add("kstuff.elf");
        var withKstuff = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [localOnion],
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf" });
        var (allowedService, allowedLauncher, _) = Harness(withKstuff, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var allowed = await allowedService.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, allowed.Outcome);
        Assert.Equal(["local/onionhen"], allowedLauncher.Launched);
    }

    [Fact]
    public async Task Launch_checks_the_selected_onionhen_slot_when_another_repository_entry_is_listed()
    {
        using var setup = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta7");
        var pin = setup.Manifest.Payloads.Single(payload => payload.Id == PayloadDependencies.OnionHen);
        var pinnedPath = BootSettings.PayloadStorageRoot + "repo/onionhen/onionhen.elf";
        var legacyPath = BootSettings.PayloadStorageRoot + "repo/onionhen-legacy/onionhen.elf";
        setup.Stored.Add(new ManagedPayload("repo/onionhen@v1.0.0-beta7", "onionhen", "onionHEN_v1.elf", pinnedPath));
        setup.Stored.Add(new ManagedPayload("repo/onionhen@v0.9.0", "onionhen", "onionHEN_v0.9.0.elf", legacyPath));
        setup.Files.AddFile(pinnedPath, SetupHarness.DummyElf(pin.UploadName));
        setup.Files.AddFile(legacyPath, SetupHarness.DummyElf("onionHEN_v0.9.0.elf"));
        setup.Ports.Add(2121);
        setup.Processes.Add("kstuff.elf");

        var pinned = new InstalledPayload(PayloadDependencies.OnionHen, "repo/onionhen@v1.0.0-beta7", "onionHEN");
        var legacy = new InstalledPayload(PayloadDependencies.OnionHen, "repo/onionhen@v0.9.0", "onionHEN");
        var legacySelected = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [pinned, legacy],
            new HashSet<string> { legacy.Slot },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf" });
        var (blockedService, blockedLauncher, _) = Harness(legacySelected, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var blocked = await blockedService.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, blocked.Outcome);
        Assert.Contains("bundled kstuff", blocked.Message, StringComparison.Ordinal);
        Assert.Empty(blockedLauncher.Launched);

        var pinnedSelected = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [pinned, legacy],
            new HashSet<string> { pinned.Slot },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf" });
        var (allowedService, allowedLauncher, _) = Harness(pinnedSelected, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var allowed = await allowedService.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Accepted, allowed.Outcome);
        Assert.Equal(["repo/onionhen@v1.0.0-beta7"], allowedLauncher.Launched);
    }

    [Fact]
    public async Task Launch_fails_closed_when_onionhen_cannot_be_verified_while_kstuff_is_running()
    {
        using var setup = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta7");
        setup.Stored.Add(new ManagedPayload("local/onionhen", null, "onionhen.elf", BootSettings.PayloadStorageRoot + "local/onionhen/onionhen.elf"));
        setup.Ports.Remove(2121);
        setup.Processes.Add("kstuff.elf");

        var localOnion = new InstalledPayload(PayloadDependencies.OnionHen, "local/onionhen", "onionhen");
        var withKstuff = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [localOnion],
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf" });
        var (service, launcher, _) = Harness(withKstuff, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Conflict, result.Outcome);
        Assert.Contains("could not be verified", result.Message, StringComparison.Ordinal);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public async Task Launch_fails_closed_when_kstuff_safety_check_throws()
    {
        using var setup = SetupHarness.Fresh().PinOnionHen("v1.0.0-beta7");
        setup.Stored.Add(new ManagedPayload("local/onionhen", null, "onionhen.elf", BootSettings.PayloadStorageRoot + "local/onionhen/onionhen.elf"));
        setup.Ports.Add(2121);
        setup.Processes.Add("kstuff.elf");
        setup.Files.Unreachable = true;

        var localOnion = new InstalledPayload(PayloadDependencies.OnionHen, "local/onionhen", "onionhen");
        var withKstuff = new PayloadCatalogSnapshot(
            true,
            true,
            null,
            [localOnion],
            new HashSet<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kstuff.elf" });
        var (service, launcher, _) = Harness(withKstuff, listening: true, manifest: setup.Manifest, setupServices: setup.Services);

        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("kstuff safety check", result.Message, StringComparison.Ordinal);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public async Task A_launch_without_elfldr_explains_that_the_manager_cannot_bootstrap_it()
    {
        var (service, launcher, _) = Harness(Available(EtaHen), listening: false);

        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("cannot start elfldr itself", result.Message, StringComparison.Ordinal);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public async Task A_missing_slot_and_a_down_manager_do_not_launch()
    {
        var missing = Harness(Available(), listening: true);
        var down = Harness(PayloadCatalogSnapshot.Unreachable("down"), listening: true);

        var missingResult = await missing.Service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);
        var downResult = await down.Service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.NotFound, missingResult.Outcome);
        Assert.Equal(OperationOutcome.Unavailable, downResult.Outcome);
        Assert.Empty(missing.Launcher.Launched);
        Assert.Empty(down.Launcher.Launched);
    }

    [Fact]
    public async Task An_unsafe_slot_is_refused()
    {
        var (service, launcher, _) = Harness(Available(new InstalledPayload(PayloadDependencies.EtaHen, "../etahen", "etaHEN")), listening: true);

        var result = await service.LaunchAsync(PayloadDependencies.EtaHen, CancellationToken.None);

        Assert.Equal(OperationOutcome.Invalid, result.Outcome);
        Assert.Empty(launcher.Launched);
    }

    private static PayloadCatalogSnapshot Available(params InstalledPayload[] installed) =>
        new(true, true, null, installed, new HashSet<string>());

    private static DependencyStatus Row(IReadOnlyList<DependencyStatus> rows, string id) => rows.Single(row => row.Id == id);

    private static (DependencyLaunchService Service, FakePayloadLauncher Launcher, CompanionStatusStore Store) Harness(
        PayloadCatalogSnapshot snapshot,
        bool listening,
        FakePayloadLauncher? launcher = null,
        SetupManifest? manifest = null,
        SetupServices? setupServices = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero));
        var options = new PS5Options { Host = "ps5", ElfldrPort = 9021 };
        var catalog = new FakePayloadCatalog { Snapshot = snapshot };
        var elfldr = new FakeElfldrProbe { Listening = listening };
        launcher ??= new FakePayloadLauncher();
        var status = new CompanionStatusService(
            options,
            ConsoleFixtures.PS5LMInstalled(),
            new FakeLlamaProbe(),
            new FakeSensorProbe(),
            catalog,
            elfldr,
            new LoadTracker(time),
            time);
        var store = new CompanionStatusStore();
        return (new DependencyLaunchService(options, catalog, launcher, elfldr, status, store, manifest, setupServices), launcher, store);
    }
}
