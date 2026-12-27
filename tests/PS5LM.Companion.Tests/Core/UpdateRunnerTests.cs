using System.Text;

using Microsoft.Extensions.Time.Testing;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class UpdateRunnerTests
{
    private const string IndexPath = "/data/voidshell/www/index.html";
    private const string ParamPath = "/data/homebrew/PPSA99581/sce_sys/param.json";
    private const string OldParam = "{\"titleId\":\"PPSA99581\",\"v\":0}";

    /// <summary>A console that setup has finished, with the stored payload files holding the pinned bytes.</summary>
    private static async Task<SetupHarness> PreparedAsync(string? onionHenVersion = null)
    {
        var harness = new SetupHarness();
        if (onionHenVersion is not null)
        {
            harness.PinOnionHen(onionHenVersion);
        }

        harness.VoidShell.SetUp([SetupHarness.TitleId]);
        harness.Files.AddFile("/data/OnionHEN/config.ini", "[app_jailbreak]\nexact_title_ids = PPSA00001\n");
        await harness.Runner(SetupHarness.Options()).RunAsync(CancellationToken.None);
        foreach (var payload in harness.Manifest.Payloads)
        {
            var local = await harness.Artifacts.FetchAsync(payload.Url, payload.Sha256, CancellationToken.None);
            var stored = harness.Stored.Single(s => s.FileName == payload.UploadName);
            harness.Files.AddFile(stored.Path!, await File.ReadAllBytesAsync(local));
        }

        harness.Events.Clear();
        harness.LoadTargets.Clear();
        return harness;
    }

    private static UpdateRunner Runner(SetupHarness h, bool apps = false, bool check = false, string? variant = null, bool restart = false, bool force = false, bool settings = false, bool upgradePayloadManager = false, bool restartApps = false, bool checkRunningPayloads = true) => new(
        h.Manifest,
        new UpdateOptions("ps5.test", variant) { IncludeApps = apps, CheckOnly = check, Restart = restart, Force = force, IncludeSettings = settings, UpgradePayloadManager = upgradePayloadManager, RestartApps = restartApps, CheckRunningPayloads = checkRunningPayloads, WaitOverride = TimeSpan.FromMilliseconds(2) },
        new SetupServices(h.Manager, h.Artifacts, h.Files, h.Probe, h.Elfldr, h.VoidShell, new SetupHarness.FakeUi(h), TimeProvider.System));

    private const string PlusQuit = "/data/PS5LM/quit";

    /// <summary>An outdated running PS5LM Plus whose state folder exists, and which takes a quit file unless told not to.</summary>
    private static void RunningOutdatedPlus(SetupHarness harness, bool takeQuit = true, bool exitAfterQuit = true)
    {
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.AddFile("/data/PS5LM/settings.json", "{}");
        harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: SetupHarness.TitleId);
        if (!takeQuit)
        {
            return;
        }

        harness.Files.AfterFileMove = path =>
        {
            if (!path.EndsWith("/quit", StringComparison.Ordinal))
            {
                return;
            }

            harness.Files.RemoveFile(path);
            if (exitAfterQuit)
            {
                harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: null);
            }
        };
    }

    private static void Stale(SetupHarness h, string fileName) =>
        h.Files.AddFile(h.Stored.Single(s => s.FileName == fileName).Path!, "old build");

    [Fact]
    public async Task Current_console_changes_nothing()
    {
        using var harness = await PreparedAsync();

        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Empty(harness.Events);
        Assert.DoesNotContain(report.Lines, l => l.Status != SetupStatus.Ok && l.Component != "PS5LM");
    }

    [Fact]
    public async Task Stale_payload_that_is_not_running_is_uploaded_and_launched()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "shadowmountplus.elf");
        harness.Processes.Remove("shadowmountplus.elf");

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(["upload:shadowmountplus.elf", "load:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Ok && l.Message.StartsWith("Updated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stale_payload_that_is_running_is_uploaded_with_a_reboot_warning()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:kstuff-lite.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "kstuff-lite" && l.Status == SetupStatus.Warn && l.Message.Contains("cannot replace it while it runs", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Update_waits_for_a_boot_autoload_before_replacing_a_stale_kstuff()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");
        harness.Processes.Remove("kstuff.elf");
        harness.AutoloadRuns.Enqueue(new AutoloadRun("countdown", 7, "", 0, 7));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("executing", 0, "local/kstuff-lite", 3, 7));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("done", 0, "", 7, 7));
        harness.OnAutoloadFinished = harness.FinishBootAutoload;

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:kstuff-lite.elf"], harness.Events);
        Assert.Contains(harness.Messages, message => message.Contains("boot autoload is running", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Component == "kstuff-lite" && l.Message.Contains("cannot replace it while it runs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_does_not_read_the_boot_autoload()
    {
        using var harness = await PreparedAsync();
        harness.AutoloadRuns.Enqueue(new AutoloadRun("executing", 0, "local/kstuff-lite", 1, 7));
        var reads = harness.AutoloadRunReads;

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(reads, harness.AutoloadRunReads);
    }

    [Fact]
    public async Task Refused_upload_falls_back_to_replacing_the_stored_file_over_ftp()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "voidshell.elf");
        harness.UploadFails.Add("voidshell.elf");
        var path = harness.Stored.Single(s => s.FileName == "voidshell.elf").Path!;

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal("ELF:voidshell.elf", harness.Files.Text(path));
        Assert.DoesNotContain(path + ".part", harness.Files.Files.Keys);
        Assert.DoesNotContain(report.Lines, l => l.Status == SetupStatus.Fail);
    }

    private const string PidFile = "/data/voidshell/voidshell.pid";

    private static SetupHarness RunningStaleVoidShell(SetupHarness harness, string pidText = "116", int? runningPid = 116)
    {
        Stale(harness, "voidshell.elf");
        harness.Files.AddFile(PidFile, pidText);
        if (runningPid is { } pid)
        {
            // elfldr names every payload it loads "payload.elf" (seen in /processes_list on a console).
            harness.Pids[pid] = "payload.elf";
            harness.PidPayloads[pid] = "voidshell.elf";
        }

        return harness;
    }

    [Fact]
    public async Task Restart_stops_the_running_copy_by_its_pid_file_and_launches_the_new_one()
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync());

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:voidshell.elf", "kill:116", "load:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("old copy was stopped", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Restart_stops_a_v1_3_0_VoidShell_named_voidshell_elf()
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync());
        harness.Pids[116] = "voidshell.elf";

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:voidshell.elf", "kill:116", "load:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("old copy was stopped", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Running_payload_is_not_restarted_without_the_restart_option()
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync());

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("--restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_refuses_a_pid_that_is_not_running()
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync(), runningPid: null);

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("not running", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ftpsrv.elf")]
    [InlineData("shadowmountplus.elf")]
    [InlineData("pldmgr.elf")]
    [InlineData("elfldr.elf")]
    [InlineData("mini-syscore.elf")]
    [InlineData("SceShellUI")]
    [InlineData("/data/voidshell.elf")]
    public async Task Restart_refuses_a_pid_whose_process_name_does_not_match_the_payload(string processName)
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync());
        harness.Pids[116] = processName;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("Not restarted", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not a pid")]
    [InlineData("1")]
    public async Task Restart_refuses_a_missing_or_unsafe_pid(string pidText)
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync(), pidText);

        await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.DoesNotContain(harness.Events, e => e.StartsWith("kill:", StringComparison.Ordinal));
    }

    private static SetupHarness CurrentStoredOlderLiveVoidShell(SetupHarness harness, string liveSemVer = "1.1.1-nefarius.4", string pidText = "116", int? runningPid = 116)
    {
        harness.VoidShell.Snapshot = harness.VoidShell.Snapshot with { SemVer = liveSemVer };
        harness.Files.AddFile(PidFile, pidText);
        if (runningPid is { } pid)
        {
            harness.Pids[pid] = "payload.elf";
            harness.PidPayloads[pid] = "voidshell.elf";
        }

        return harness;
    }

    [Fact]
    public async Task Current_stored_VoidShell_with_an_older_live_version_warns_without_restart()
    {
        using var harness = CurrentStoredOlderLiveVoidShell(await PreparedAsync());

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("still running", StringComparison.Ordinal) && l.Message.Contains("--restart", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("is current", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_replaces_an_older_live_VoidShell_when_the_stored_file_already_matches_the_pin()
    {
        using var harness = CurrentStoredOlderLiveVoidShell(await PreparedAsync());

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["kill:116", "load:voidshell.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("old copy was stopped", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Restart_warns_when_the_stored_VoidShell_is_current_but_the_pid_file_is_stale()
    {
        using var harness = CurrentStoredOlderLiveVoidShell(await PreparedAsync(), runningPid: null);

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("Not restarted", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok);
    }

    [Fact]
    public async Task Check_reports_an_older_live_VoidShell_when_the_stored_file_already_matches_the_pin()
    {
        using var harness = CurrentStoredOlderLiveVoidShell(await PreparedAsync());

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.ExitCode);
        Assert.Contains(report.Updates, update => update.Id == "voidshell" && update.Detail.Contains("still running", StringComparison.Ordinal));
        Assert.Empty(harness.Events);
    }

    [Fact]
    public async Task Hash_check_does_not_cache_an_older_live_VoidShell_when_running_payloads_are_not_checked()
    {
        using var harness = CurrentStoredOlderLiveVoidShell(await PreparedAsync());

        var report = await Runner(harness, check: true, checkRunningPayloads: false).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Empty(report.Updates);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("is current", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.4.2")]
    [InlineData("1.4.3")]
    [InlineData(null)]
    public async Task Current_stored_VoidShell_stays_current_when_the_live_version_is_not_older(string? liveSemVer)
    {
        using var harness = await PreparedAsync();
        harness.VoidShell.Snapshot = harness.VoidShell.Snapshot with { SemVer = liveSemVer };

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("is current", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Current_stored_VoidShell_stays_current_when_VoidShell_is_unavailable()
    {
        using var harness = await PreparedAsync();
        harness.VoidShell.Snapshot = AppProviderSnapshot.Unavailable(AppProviderKind.VoidShell, "down");

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Ok && l.Message.Contains("is current", StringComparison.Ordinal));
    }

    private static SetupHarness RunningStaleShadowMount(SetupHarness harness, int? pid = 42)
    {
        Stale(harness, "shadowmountplus.elf");
        if (pid is int id)
        {
            harness.Pids[id] = "shadowmountplus.elf";
        }

        return harness;
    }

    [Fact]
    public async Task Restart_relaunches_a_self_replacing_payload_and_waits_for_the_new_pid()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        harness.HandoffPid = 77;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf", "load:shadowmountplus.elf"], harness.Events);
        Assert.Equal("shadowmountplus.elf", harness.Pids[77]);
        Assert.DoesNotContain(42, harness.Pids.Keys);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    private static SetupHarness RunningStaleFtpsrv(SetupHarness harness)
    {
        Stale(harness, "ftpsrv.elf");
        harness.Pids[31] = "ftpsrv.elf";
        return harness;
    }

    private const string LocalFtpsrvPath = "/data/pldmgr/payloads/local/ftpsrv/ftpsrv.elf";
    private const string RepoFtpsrvPath = "/data/pldmgr/payloads/repo/ftpsrv@e8cce5d1/ftpsrv_v0.21.1.elf";

    /// <summary>
    /// Payload Manager lists the upstream repository copy (same id, different file) ahead of the companion's upload.
    /// </summary>
    private static void ListRepositoryFtpsrvFirst(SetupHarness harness, byte[] repoBytes)
    {
        var index = harness.Stored.FindIndex(s => s.Slot == "local/ftpsrv");
        harness.Stored[index] = harness.Stored[index] with { Path = LocalFtpsrvPath };
        harness.Files.AddFile(RepoFtpsrvPath, repoBytes);
        harness.Stored.Insert(0, new ManagedPayload("repo/ftpsrv@e8cce5d1", "ftpsrv", "ftpsrv_v0.21.1.elf", RepoFtpsrvPath));
    }

    [Fact]
    public async Task Check_compares_the_local_slot_when_a_repository_entry_shares_the_id()
    {
        using var harness = await PreparedAsync();
        var pinned = await File.ReadAllBytesAsync(await harness.Artifacts.FetchAsync(
            harness.Manifest.Payloads.Single(p => p.Id == "ftpsrv").Url, string.Empty, CancellationToken.None));
        harness.Files.AddFile(LocalFtpsrvPath, pinned);
        ListRepositoryFtpsrvFirst(harness, "upstream v0.21.1"u8.ToArray());

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Empty(report.Updates);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("current", StringComparison.Ordinal));
        Assert.Empty(harness.Events);
        Assert.Equal("upstream v0.21.1", harness.Files.Text(RepoFtpsrvPath));
    }

    [Fact]
    public async Task Stale_local_copy_is_replaced_when_a_repository_entry_already_matches_the_pin()
    {
        using var harness = await PreparedAsync();
        var pinned = await File.ReadAllBytesAsync(await harness.Artifacts.FetchAsync(
            harness.Manifest.Payloads.Single(p => p.Id == "ftpsrv").Url, string.Empty, CancellationToken.None));
        harness.Files.AddFile(LocalFtpsrvPath, "old local build");
        ListRepositoryFtpsrvFirst(harness, pinned);
        harness.Pids[31] = "ftpsrv.elf";
        harness.HandoffPid = 88;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf", "load:ftpsrv.elf"], harness.Events);
        Assert.Equal(["local/ftpsrv"], harness.LoadTargets);
        Assert.Equal(pinned, harness.Files.Files[RepoFtpsrvPath]);
        Assert.DoesNotContain(harness.Files.Moves, m => m.From == RepoFtpsrvPath || m.To == RepoFtpsrvPath);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_hands_ftpsrv_over_while_a_title_is_running()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: SetupHarness.TitleId);
        harness.HandoffPid = 88;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf", "load:ftpsrv.elf"], harness.Events);
        Assert.Equal("ftpsrv.elf", harness.Pids[88]);
        Assert.DoesNotContain(31, harness.Pids.Keys);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_handoff_matches_ftpsrv_elf_and_ignores_ps5lm_ftpsrv()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        harness.Pids[99] = "ps5lm-ftpsrv";
        harness.HandoffPid = 88;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf", "load:ftpsrv.elf"], harness.Events);
        Assert.Equal("ftpsrv.elf", harness.Pids[88]);
        Assert.Equal("ps5lm-ftpsrv", harness.Pids[99]);
        Assert.DoesNotContain(31, harness.Pids.Keys);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_does_not_treat_ps5lm_ftpsrv_as_the_running_ftpsrv()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "ftpsrv.elf");
        harness.Pids[99] = "ps5lm-ftpsrv";

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf"], harness.Events);
        Assert.Equal("ps5lm-ftpsrv", harness.Pids[99]);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Warn && l.Message.Contains("no running process matches", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_hands_ftpsrv_over_when_voidshell_cannot_say()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        harness.VoidShell.Snapshot = PS5LM.Companion.Core.Abstractions.AppProviderSnapshot.Unavailable(harness.VoidShell.Kind, "down");
        harness.HandoffPid = 88;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf", "load:ftpsrv.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok);
    }

    [Fact]
    public async Task Restart_warns_when_ftpsrv_hands_over_but_does_not_listen()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        harness.HandoffPid = 88;
        harness.DropPortOnLoad = true;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Warn && l.Message.Contains("2121", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ftpsrv_that_answers_but_fails_transfers_is_replaced_once()
    {
        using var harness = await PreparedAsync();
        var path = harness.Stored.Single(s => s.FileName == "ftpsrv.elf").Path!;
        harness.Files.Unreadable.Add(path);
        harness.Pids[31] = "ftpsrv.elf";
        harness.HandoffPid = 88;

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Events.Count(e => e == "upload:ftpsrv.elf"));
        Assert.Equal(1, harness.Events.Count(e => e == "load:ftpsrv.elf"));
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ftpsrv_recovery_waits_for_the_new_server_to_listen()
    {
        using var harness = await PreparedAsync();
        var path = harness.Stored.Single(s => s.FileName == "ftpsrv.elf").Path!;
        harness.Files.Unreadable.Add(path);
        harness.Pids[31] = "ftpsrv.elf";
        harness.HandoffPid = 88;
        harness.DropPortOnLoad = true;

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Fail && l.Message.Contains("not answering", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Warn && l.Message.StartsWith("Could not read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ftpsrv_recovery_replaces_a_file_in_use_over_ftp_when_ftp_answers()
    {
        using var harness = await PreparedAsync();
        var path = harness.Stored.Single(s => s.FileName == "ftpsrv.elf").Path!;
        harness.Files.Unreadable.Add(path);
        harness.UploadFails.Add("ftpsrv.elf");
        harness.Pids[31] = "ftpsrv.elf";
        harness.HandoffPid = 88;

        await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Contains((path + ".part", path), harness.Files.Moves);
        Assert.Contains("load:ftpsrv.elf", harness.Events);
    }

    [Fact]
    public async Task Dead_ftpsrv_whose_file_cannot_be_replaced_reports_a_reboot()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "ftpsrv.elf");
        harness.Ports.Remove(2121);
        harness.UploadFails.Add("ftpsrv.elf");

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.DoesNotContain(harness.Files.Moves, m => m.To.EndsWith("/ftpsrv.elf", StringComparison.Ordinal));
        Assert.DoesNotContain("load:ftpsrv.elf", harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Warn && l.Message.Contains("reboot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dead_ftpsrv_is_only_reported_when_checking()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "ftpsrv.elf");
        harness.Ports.Remove(2121);

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "Payloads" && l.Status == SetupStatus.Fail);
    }

    [Fact]
    public async Task Stale_ftpsrv_is_not_restarted_without_the_restart_option()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:ftpsrv.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Warn && l.Message.Contains("--restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dead_stale_ftpsrv_is_uploaded_and_launched()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "ftpsrv.elf");
        harness.Ports.Remove(2121);

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        // The fake Payload Manager does not write the uploaded bytes to the stored file, so the later comparison still sees the old build.
        Assert.Equal(["upload:ftpsrv.elf", "load:ftpsrv.elf"], harness.Events.Take(2));
        Assert.Contains(report.Lines, l => l.Component == "ftpsrv" && l.Status == SetupStatus.Ok && l.Message.Contains("Was not answering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_warns_when_the_self_replacing_payload_keeps_the_old_pid()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf", "load:shadowmountplus.elf"], harness.Events);
        Assert.Contains(42, harness.Pids.Keys);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("did not hand over", StringComparison.Ordinal));
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Restart_does_not_relaunch_a_self_replacing_payload_while_a_title_is_running()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: SetupHarness.TitleId);
        harness.HandoffPid = 77;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("a title is running", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_does_not_relaunch_a_self_replacing_payload_when_voidshell_cannot_say(bool voidShellMissing)
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        harness.HandoffPid = 77;
        if (voidShellMissing)
        {
            harness.VoidShell.Snapshot = PS5LM.Companion.Core.Abstractions.AppProviderSnapshot.Unavailable(harness.VoidShell.Kind, "down");
        }
        else
        {
            harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: false);
        }

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("not reporting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Self_replacing_payload_is_not_restarted_without_the_restart_option()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("--restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_does_not_launch_a_self_replacing_payload_when_its_pid_is_not_listed()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync(), pid: null);

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("no running process", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_does_not_launch_a_self_replacing_payload_when_process_ids_cannot_be_read()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        harness.ProcessIdsUnreadable = true;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("process list", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_warns_when_the_self_replacing_launch_is_refused()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        harness.LoadFails.Add("shadowmountplus.elf");

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:shadowmountplus.elf"], harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Warn && l.Message.Contains("Failed to launch payload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_does_not_relaunch_when_the_old_copy_still_answers()
    {
        using var harness = RunningStaleVoidShell(await PreparedAsync());
        harness.KillsAreIneffective = true;

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("load:voidshell.elf", harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("another copy", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/data/pldmgr/payloads/../../homebrew/PPSA99581/eboot.bin")]
    [InlineData("/data/homebrew/PPSA99581/eboot.bin")]
    [InlineData("/etc/passwd")]
    [InlineData("/data/pldmgr/payloads//x.elf")]
    public async Task Stored_path_outside_payload_storage_is_neither_read_nor_replaced(string path)
    {
        using var harness = await PreparedAsync();
        var index = harness.Stored.FindIndex(s => s.FileName == "voidshell.elf");
        harness.Stored[index] = harness.Stored[index] with { Path = path };
        harness.Files.AddFile(path, "keep me");
        harness.UploadFails.Add("voidshell.elf");

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal("keep me", harness.Files.Text(path));
        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("outside", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Process_based_payload_is_left_stale_when_the_process_list_cannot_be_read()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");
        harness.ProcessListUnreadable = true;

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "kstuff-lite" && l.Status == SetupStatus.Warn && l.Message.Contains("process list", StringComparison.Ordinal));

        // Still stale, so the next run with a readable list picks it up.
        harness.ProcessListUnreadable = false;
        harness.Processes.Remove("kstuff.elf");
        await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(["upload:kstuff-lite.elf", "load:kstuff-lite.elf"], harness.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archive_for_another_title_is_a_failure_even_when_checking(bool check)
    {
        using var harness = await PreparedAsync();
        harness.Manifest = harness.Manifest with
        {
            Apps = harness.Manifest.Apps.Select(a => a.Id == "ps5lmplus" ? a with { TitleId = "PPSA11111" } : a).ToList(),
        };
        harness.Files.AddFile("/data/homebrew/PPSA11111/sce_sys/param.json", OldParam);

        var report = await Runner(harness, apps: true, check: check).RunAsync(CancellationToken.None);

        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Fail && l.Message.Contains("PPSA99581", StringComparison.Ordinal));
        Assert.Equal(0, report.Pending);
        Assert.Equal(2, report.ExitCode);
    }

    [Fact]
    public async Task Payload_that_is_not_stored_is_reported_not_installed()
    {
        using var harness = await PreparedAsync();
        harness.Stored.RemoveAll(s => s.FileName == "voidshell.elf");

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "VoidShell" && l.Status == SetupStatus.Warn && l.Message.Contains("run setup", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Stale_dashboard_page_is_replaced()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(IndexPath, "old page");

        await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(Encoding.UTF8.GetString(SetupHarness.FakeStore.DashboardBytes), harness.Files.Text(IndexPath));
        Assert.DoesNotContain(IndexPath + ".part", harness.Files.Files.Keys);
    }

    [Fact]
    public async Task Check_reports_updates_with_exit_code_3_and_writes_nothing()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");
        harness.Files.AddFile(IndexPath, "old page");
        harness.Files.AddFile(ParamPath, OldParam);

        var report = await Runner(harness, apps: true, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.ExitCode);
        Assert.Equal(3, report.Pending);
        Assert.Empty(harness.Events);
        Assert.Equal("old page", harness.Files.Text(IndexPath));
        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Equal(["kstuff-lite", "voidshell", "ps5lmplus"], report.Updates.Select(update => update.Id).ToArray());
    }

    [Fact]
    public async Task Check_lists_a_structured_update_for_an_older_payload_manager()
    {
        using var harness = await PreparedAsync();
        harness.Version = "0.6.0";

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.ExitCode);
        var update = Assert.Single(report.Updates);
        Assert.Equal("pldmgr", update.Id);
        Assert.Equal("Payload Manager", update.Name);
        Assert.Equal(harness.Manifest.PayloadManager.Version, update.Pinned);
    }

    [Fact]
    public async Task Update_upgrades_an_older_0_6_x_payload_manager_over_ftp_and_checks_it_once()
    {
        using var harness = await PreparedAsync();
        harness.Version = "0.6.3";
        harness.Messages.Clear();
        harness.AutoloadRuns.Enqueue(new AutoloadRun("done", 0, "DONE", 7, 7));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("disabled", -1, null, 0, 0));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));

        var report = await Runner(harness, upgradePayloadManager: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal("0.6.6", harness.Version);
        Assert.True(harness.Files.Has(PayloadManagerUpgrade.SelfUpdateDirectory + "pldmgr_v0.6.6.elf"));
        Assert.DoesNotContain("upload:pldmgr_v0.6.6.elf", harness.Events);
        Assert.Equal(1, harness.Messages.Count(m => m.StartsWith("Checking Payload Manager on ", StringComparison.Ordinal)));
        Assert.Contains(report.Lines, l => l.Component == "Payload Manager" && l.Status == SetupStatus.Ok && l.Message.StartsWith("Upgraded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_does_not_flag_payloads_whose_stored_file_cannot_be_downloaded()
    {
        using var harness = await PreparedAsync();
        foreach (var stored in harness.Stored)
        {
            harness.Files.Unreadable.Add(stored.Path!);
        }

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.Pending);
        Assert.Empty(report.Updates);
        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "kstuff-lite" && l.Status == SetupStatus.Warn && l.Message.StartsWith("Could not read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_does_not_overwrite_a_stored_file_it_could_not_read()
    {
        using var harness = await PreparedAsync();
        var path = harness.Stored.Single(s => s.FileName == "kstuff-lite.elf").Path!;
        harness.Files.Unreadable.Add(path);

        await Runner(harness).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("upload:kstuff-lite.elf", harness.Events);
    }

    [Fact]
    public async Task Update_leaves_a_payload_alone_when_its_folder_cannot_be_listed()
    {
        using var harness = await PreparedAsync();
        var path = harness.Stored.Single(s => s.FileName == "kstuff-lite.elf").Path!;
        harness.Files.Unreadable.Add(path);
        harness.Files.Unlistable.Add(path[..path.LastIndexOf('/')]);

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, l => l.Component == "kstuff-lite" && l.Status == SetupStatus.Warn);
    }

    [Fact]
    public async Task Check_flags_a_payload_whose_folder_lists_successfully_but_is_empty()
    {
        using var harness = await PreparedAsync();
        var stored = harness.Stored.Single(s => s.FileName == "kstuff-lite.elf");
        const string folder = "/data/pldmgr/payloads/local/kstuff-lite";
        harness.Stored[harness.Stored.IndexOf(stored)] = stored with { Path = folder + "/kstuff-lite.elf" };
        harness.Files.AddDirectory(folder);
        var listing = await harness.Files.TryListAsync(folder, CancellationToken.None);
        Assert.NotNull(listing);
        Assert.Empty(listing);

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal("kstuff-lite", Assert.Single(report.Updates).Id);
        Assert.Empty(harness.Events);
    }

    [Fact]
    public async Task Check_does_not_flag_an_unreadable_extra_file_or_param_json()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.Unreadable.Add(IndexPath);
        harness.Files.Unreadable.Add(ParamPath);

        var report = await Runner(harness, apps: true, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.Pending);
        Assert.Empty(report.Updates);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn);
    }

    [Fact]
    public async Task Check_still_flags_a_stored_file_that_is_readable_but_different()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");

        var report = await Runner(harness, check: true).RunAsync(CancellationToken.None);

        Assert.Equal("kstuff-lite", Assert.Single(report.Updates).Id);
    }

    [Fact]
    public async Task Check_lists_no_updates_when_everything_is_current()
    {
        using var harness = await PreparedAsync();

        var report = await Runner(harness, apps: true, check: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(0, report.Pending);
        Assert.Empty(report.Updates);
    }

    [Fact]
    public async Task App_is_left_alone_without_the_apps_option()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);

        await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
    }

    [Fact]
    public async Task Newer_installed_app_is_not_downgraded_or_flagged()
    {
        using var harness = await PreparedAsync();
        const string Newer = """{"titleId":"PPSA99581","contentVersion":"01.012.000"}""";
        harness.Files.AddFile(ParamPath, Newer);

        var check = await Runner(harness, apps: true, check: true).RunAsync(CancellationToken.None);
        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, check.ExitCode);
        Assert.DoesNotContain(check.Updates, update => update.Id == "ps5lmplus");
        Assert.Equal(0, report.ExitCode);
        Assert.Equal(Newer, harness.Files.Text(ParamPath));
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("newer than pinned v0.8.3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Force_replaces_a_newer_installed_app()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, """{"titleId":"PPSA99581","contentVersion":"01.012.000"}""");

        var report = await Runner(harness, apps: true, force: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
    }

    [Fact]
    public async Task Installed_app_is_updated_in_place_and_an_absent_variant_is_not_installed()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);

        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(harness.Files.Files.Keys, k => k.Contains("PPSA99575", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Component == "PS5LM" && l.Message.Contains("Not installed", StringComparison.Ordinal));
        Assert.Contains(("/data/homebrew/PPSA99581/eboot.bin", "755"), harness.Files.Permissions);
        Assert.Contains(("/data/homebrew/PPSA99581/sce_module/libc.prx", "755"), harness.Files.Permissions);
    }

    [Theory]
    [InlineData(SetupHarness.ParamPs5lm012)]
    [InlineData("""{"titleId":"PPSA99575","contentVersion":null}""")]
    public async Task Update_apps_upgrades_PS5LM_0_12_or_an_unknown_version_to_0_13(string installedParam)
    {
        using var harness = await PreparedAsync();
        harness.MatchAppZipToUrl = true;
        harness.VoidShell.SetUp([SetupHarness.Ps5lmTitleId]);
        const string Param = "/data/homebrew/PPSA99575/sce_sys/param.json";
        const string Settings = "/data/PS5LM/settings.json";
        const string SettingsContent = """{"api_key":"fixture-key","auto_load":true}""";
        harness.Files.AddFile(Param, installedParam);
        harness.Files.AddFile(Settings, SettingsContent);

        var upgraded = await Runner(harness, apps: true, variant: "ps5lm").RunAsync(CancellationToken.None);

        Assert.Equal(0, upgraded.ExitCode);
        Assert.Equal(SetupHarness.ParamPs5lm013, harness.Files.Text(Param));
        Assert.Equal(SettingsContent, harness.Files.Text(Settings));
        Assert.Equal("ELF", harness.Files.Text("/data/homebrew/PPSA99575/eboot.bin"));
        Assert.Equal("PS5LM FTP ELF", harness.Files.Text("/data/homebrew/PPSA99575/payloads/ps5lm-ftpsrv.elf"));
        Assert.Contains(("/data/homebrew/PPSA99575/eboot.bin", "755"), harness.Files.Permissions);
        Assert.Contains(("/data/homebrew/PPSA99575/sce_module/libc.prx", "755"), harness.Files.Permissions);

        harness.Files.Permissions.Clear();
        var current = await Runner(harness, apps: true, variant: "ps5lm").RunAsync(CancellationToken.None);

        Assert.Equal(0, current.ExitCode);
        Assert.Contains(current.Lines, l => l.Component == "PS5LM" && l.Status == SetupStatus.Ok && l.Message == "v0.13.0 is current.");
        Assert.Empty(harness.Files.Permissions);
    }

    [Fact]
    public async Task Update_apps_leaves_PS5LM_0_14_in_place_unless_forced()
    {
        using var harness = await PreparedAsync();
        harness.MatchAppZipToUrl = true;
        harness.VoidShell.SetUp([SetupHarness.Ps5lmTitleId]);
        const string Newer = """{"titleId":"PPSA99575","contentVersion":"01.014.000"}""";
        const string Param = "/data/homebrew/PPSA99575/sce_sys/param.json";
        harness.Files.AddFile(Param, Newer);
        harness.Files.Permissions.Clear();

        var check = await Runner(harness, apps: true, variant: "ps5lm", check: true).RunAsync(CancellationToken.None);
        var kept = await Runner(harness, apps: true, variant: "ps5lm").RunAsync(CancellationToken.None);

        Assert.Equal(0, check.ExitCode);
        Assert.DoesNotContain(check.Updates, update => update.Id == "ps5lm");
        Assert.Equal(0, kept.ExitCode);
        Assert.Equal(Newer, harness.Files.Text(Param));
        Assert.Empty(harness.Files.Permissions);
        Assert.Contains(kept.Lines, l => l.Component == "PS5LM" && l.Status == SetupStatus.Warn && l.Message.Contains("newer than pinned v0.13.0", StringComparison.Ordinal));

        var forced = await Runner(harness, apps: true, variant: "ps5lm", force: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, forced.ExitCode);
        Assert.Equal(SetupHarness.ParamPs5lm013, harness.Files.Text(Param));
    }

    [Fact]
    public async Task A_failed_chmod_does_not_fail_an_app_update()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.FailPermissions = true;

        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
        Assert.Contains(harness.Files.Permissions, p => p.Path.EndsWith("/eboot.bin", StringComparison.Ordinal) && p.Mode == "755");
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("mode 755", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Running_app_is_not_overwritten()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: SetupHarness.TitleId);

        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("running", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);
    }

    [Theory]
    [InlineData(true, true, false, "Launched")]
    [InlineData(true, true, true, "already running")]
    [InlineData(true, false, false, "Queued")]
    [InlineData(false, false, false, "timed out")]
    public async Task Restart_apps_closes_a_running_outdated_app_updates_it_and_launches_it_again(
        bool accepted, bool confirmed, bool already, string expected)
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness);
        harness.VoidShell.Result = new(true, accepted, accepted ? "ok" : "timed out", confirmed, already);

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
        var (temporary, _) = Assert.Single(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.EndsWith(".tmp", temporary);
        Assert.Contains(temporary, harness.Files.Writes);
        Assert.DoesNotContain(PlusQuit, harness.Files.Writes);
        Assert.False(harness.Files.Has(temporary));
        Assert.DoesNotContain(PlusQuit, harness.Files.Files.Keys);
        Assert.Equal([SetupHarness.TitleId], harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Ok && l.Message.Contains("Closed", StringComparison.Ordinal));
        var status = accepted ? SetupStatus.Ok : SetupStatus.Warn;
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == status && l.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_apps_updates_a_stopped_app_and_does_not_launch_it()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.AddFile("/data/PS5LM/settings.json", "{}");

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);
    }

    [Fact]
    public async Task Restart_apps_does_not_close_a_current_or_newer_running_app()
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile("/data/PS5LM/settings.json", "{}");
        harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: true, active: SetupHarness.TitleId);
        harness.Files.AddFile(ParamPath, SetupHarness.ParamV1);

        var current = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, current.ExitCode);
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);

        const string Newer = """{"titleId":"PPSA99581","contentVersion":"01.012.000"}""";
        harness.Files.AddFile(ParamPath, Newer);
        var kept = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(Newer, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(kept.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("newer than pinned", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_only_never_closes_or_launches_a_running_app()
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness);

        var report = await Runner(harness, apps: true, check: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.ExitCode);
        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);
    }

    [Fact]
    public async Task Restart_apps_skips_an_ambiguous_running_title()
    {
        using var harness = await PreparedAsync();
        harness.MatchAppZipToUrl = true;
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.AddFile("/data/homebrew/PPSA99575/sce_sys/param.json", """{"titleId":"PPSA99575","contentVersion":"01.011.000"}""");
        harness.Files.AddFile("/data/PS5LM/settings.json", "{}");
        harness.VoidShell.SetUp([SetupHarness.TitleId, SetupHarness.Ps5lmTitleId], runningKnown: true, active: "PPSA99");

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Equal("""{"titleId":"PPSA99575","contentVersion":"01.011.000"}""", harness.Files.Text("/data/homebrew/PPSA99575/sce_sys/param.json"));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To.EndsWith("/quit", StringComparison.Ordinal));
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Status == SetupStatus.Warn && l.Message.Contains("Cannot tell", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_apps_preserves_a_quit_file_that_is_pending_before_publication(bool arrivesDuringUpload)
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness);
        const string pending = "another client's quit command\n";
        if (arrivesDuringUpload)
        {
            harness.Files.AfterWrite = path =>
            {
                if (path.StartsWith(PlusQuit + ".companion-", StringComparison.Ordinal))
                {
                    harness.Files.AddFile(PlusQuit, pending);
                }
            };
        }
        else
        {
            harness.Files.AddFile(PlusQuit, pending);
        }

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Equal(pending, harness.Files.Text(PlusQuit));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.DoesNotContain(harness.Files.Files.Keys, path => path.StartsWith(PlusQuit + ".companion-", StringComparison.Ordinal));
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("previous command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_apps_withdraws_a_quit_file_nobody_takes()
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness, takeQuit: false);

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(PlusQuit, harness.Files.Files.Keys);
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("quit request", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_apps_withdraws_an_ambiguous_quit_and_does_not_update_or_relaunch(bool published)
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness, takeQuit: false);
        if (published)
        {
            harness.Files.AfterFileMove = path =>
            {
                if (path == PlusQuit)
                {
                    Assert.True(harness.Files.HasDirectPeer);
                    throw new ConsoleUnreachableException();
                }
            };
        }
        else
        {
            harness.Files.BeforeFileMove = (_, path) =>
            {
                if (path == PlusQuit)
                {
                    Assert.True(harness.Files.HasDirectPeer);
                    throw new ConsoleUnreachableException();
                }
            };
        }

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.False(harness.Files.Has(PlusQuit));
        var temporary = Assert.Single(harness.Files.Writes, path => path.StartsWith(PlusQuit + ".companion-", StringComparison.Ordinal));
        Assert.Contains(("Delete", temporary), harness.Files.Operations);
        Assert.False(harness.Files.Has(temporary));
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("no longer present", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_apps_does_not_overwrite_when_the_app_does_not_exit()
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness, exitAfterQuit: false);

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("still running", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_apps_does_not_relaunch_when_the_install_fails()
    {
        using var harness = await PreparedAsync();
        RunningOutdatedPlus(harness);
        var take = harness.Files.AfterFileMove;
        harness.Files.AfterFileMove = path =>
        {
            take?.Invoke(path);
            if (path.EndsWith("/quit", StringComparison.Ordinal))
            {
                harness.Ports.Remove(2121);
            }
        };

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Fail && l.Message.Contains("ftpsrv is not answering", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("was closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_apps_lets_shadowmountplus_hand_over_then_relaunches_the_app()
    {
        using var harness = RunningStaleShadowMount(await PreparedAsync());
        RunningOutdatedPlus(harness);
        harness.HandoffPid = 77;

        var report = await Runner(harness, apps: true, restart: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamV1, harness.Files.Text(ParamPath));
        Assert.Contains(report.Lines, l => l.Component == "ShadowMountPlus" && l.Status == SetupStatus.Ok && l.Message.Contains("handed over", StringComparison.Ordinal));
        Assert.Equal([SetupHarness.TitleId], harness.VoidShell.Launched);
    }

    [Theory]
    [InlineData("01.010.000", "/data/PS5LM", true)]
    [InlineData("01.011.000", "/mnt/sandbox/PPSA99575_000/download0/PS5LM", false)]
    [InlineData("01.012.000", "/mnt/sandbox/PPSA99575_000/download0/PS5LM", false)]
    [InlineData(null, "/data/PS5LM", true)]
    public async Task Restart_apps_writes_quit_on_the_state_root_for_the_installed_version(string? contentVersion, string stateRoot, bool alsoCreateFallback)
    {
        using var harness = await PreparedAsync();
        harness.MatchAppZipToUrl = true;
        var param = contentVersion is null
            ? """{"titleId":"PPSA99575"}"""
            : $"{{\"titleId\":\"PPSA99575\",\"contentVersion\":\"{contentVersion}\"}}";
        harness.Files.AddFile("/data/homebrew/PPSA99575/sce_sys/param.json", param);
        harness.Files.AddFile(stateRoot + "/settings.json", "{}");
        if (alsoCreateFallback)
        {
            harness.Files.AddFile("/mnt/sandbox/PPSA99575_000/download0/PS5LM/settings.json", "{}");
        }

        harness.VoidShell.SetUp([SetupHarness.Ps5lmTitleId], runningKnown: true, active: SetupHarness.Ps5lmTitleId);
        harness.Files.AfterFileMove = path =>
        {
            if (!path.EndsWith("/quit", StringComparison.Ordinal))
            {
                return;
            }

            harness.Files.RemoveFile(path);
            harness.VoidShell.SetUp([SetupHarness.Ps5lmTitleId], runningKnown: true, active: null);
        };

        var report = await Runner(harness, apps: true, variant: "ps5lm", restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(SetupHarness.ParamPs5lm013, harness.Files.Text("/data/homebrew/PPSA99575/sce_sys/param.json"));
        Assert.Equal(stateRoot + "/quit", Assert.Single(harness.Files.Moves, move => move.To.EndsWith("/quit", StringComparison.Ordinal)).To);
        Assert.Equal([SetupHarness.Ps5lmTitleId], harness.VoidShell.Launched);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_apps_does_not_close_when_the_running_state_is_unknown(bool voidShellAnswers)
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        harness.Files.AddFile("/data/PS5LM/settings.json", "{}");
        if (voidShellAnswers)
        {
            harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: false);
        }
        else
        {
            harness.VoidShell.Snapshot = PS5LM.Companion.Core.Abstractions.AppProviderSnapshot.Unavailable(harness.VoidShell.Kind, "down");
        }

        var report = await Runner(harness, apps: true, restartApps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.DoesNotContain(harness.Files.Moves, move => move.To == PlusQuit);
        Assert.Empty(harness.VoidShell.Launched);
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("Cannot tell", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task App_is_not_overwritten_when_the_running_state_is_unknown(bool voidShellAnswers)
    {
        using var harness = await PreparedAsync();
        harness.Files.AddFile(ParamPath, OldParam);
        if (voidShellAnswers)
        {
            harness.VoidShell.SetUp([SetupHarness.TitleId], runningKnown: false);
        }
        else
        {
            harness.VoidShell.Snapshot = PS5LM.Companion.Core.Abstractions.AppProviderSnapshot.Unavailable(harness.VoidShell.Kind, "down");
        }

        var report = await Runner(harness, apps: true).RunAsync(CancellationToken.None);

        Assert.Equal(OldParam, harness.Files.Text(ParamPath));
        Assert.Contains(report.Lines, l => l.Component == "PS5LM Plus" && l.Status == SetupStatus.Warn && l.Message.Contains("Cannot tell", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unprepared_console_fails_and_points_to_setup()
    {
        using var harness = new SetupHarness();
        harness.Ports.Remove(8084);

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(2, report.ExitCode);
        Assert.Contains(report.Lines, l => l.Message.Contains("run setup", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Settings_check_reports_drift_and_changes_nothing()
    {
        using var harness = await PreparedAsync();
        var list = harness.Autoload.List;
        harness.Autoload = harness.Autoload with { DelaySeconds = 3, DelayReported = true };

        var report = await Runner(harness, check: true, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(3, report.ExitCode);
        Assert.Equal("autoload-delay", Assert.Single(report.Settings).Id);
        Assert.Equal(3, harness.Autoload.DelaySeconds);
        Assert.Equal(list, harness.Autoload.List);
    }

    [Fact]
    public async Task Settings_apply_raises_the_countdown_and_keeps_a_foreign_entry()
    {
        using var harness = await PreparedAsync();
        var bak = harness.Files.Text("/data/OnionHEN/config.ini.bak");
        harness.Autoload = new AutoloadConfig(true, harness.Autoload.List.Replace("!8000", "!1000", StringComparison.Ordinal) + ",!3000,local/mine", 3, true);

        var report = await Runner(harness, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(10, harness.Autoload.DelaySeconds);
        Assert.Contains("!8000", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains("local/mine", harness.Autoload.List, StringComparison.Ordinal);
        Assert.DoesNotContain("!1000", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Equal(bak, harness.Files.Text("/data/OnionHEN/config.ini.bak"));
    }

    [Fact]
    public async Task Settings_apply_leaves_bundled_kstuff_when_kstuff_lite_is_not_stored()
    {
        using var harness = await PreparedAsync();
        harness.Stored.RemoveAll(item => item.FileName == "kstuff-lite.elf");
        var config = harness.Files.Text("/data/OnionHEN/config.ini")!.Replace("autoload=false", "autoload=true", StringComparison.Ordinal);
        harness.Files.AddFile("/data/OnionHEN/config.ini", config);
        await harness.Files.DeleteAsync("/data/OnionHEN/no_kstuff", CancellationToken.None);

        var report = await Runner(harness, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(config, harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Null(harness.Files.Text("/data/OnionHEN/no_kstuff"));
    }

    [Fact]
    public async Task Settings_apply_changes_nothing_when_no_pinned_payload_is_stored()
    {
        using var harness = await PreparedAsync();
        harness.Stored.Clear();
        var list = harness.Autoload.List;
        var config = harness.Files.Text("/data/OnionHEN/config.ini");

        var report = await Runner(harness, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(list, harness.Autoload.List);
        Assert.Equal(config, harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Contains(report.Lines, line => line.Status == SetupStatus.Warn && line.Message.Contains("were not changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Settings_check_ignores_bundled_kstuff_when_kstuff_lite_is_not_stored()
    {
        using var harness = await PreparedAsync();
        harness.Stored.RemoveAll(item => item.FileName == "kstuff-lite.elf");
        harness.Files.AddFile("/data/OnionHEN/config.ini", harness.Files.Text("/data/OnionHEN/config.ini")!.Replace("autoload=false", "autoload=true", StringComparison.Ordinal));

        var report = await Runner(harness, check: true, settings: true).RunAsync(CancellationToken.None);

        Assert.DoesNotContain(report.Settings, item => item.Id == "onionhen-kstuff");
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task Settings_apply_on_a_current_console_is_idempotent()
    {
        using var harness = await PreparedAsync();
        var list = harness.Autoload.List;
        var config = harness.Files.Text("/data/OnionHEN/config.ini");
        var bak = harness.Files.Text("/data/OnionHEN/config.ini.bak");

        var report = await Runner(harness, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(list, harness.Autoload.List);
        Assert.Equal(config, harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Equal(bak, harness.Files.Text("/data/OnionHEN/config.ini.bak"));
        Assert.Empty(report.Settings);
    }

    [Fact]
    public async Task Upgrading_v090_to_v1_without_settings_warns_when_kstuff_lite_is_absent()
    {
        using var harness = await PreparedAsync("v0.9.0");
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };
        harness.PinOnionHen("v1.0.0-beta9");
        Stale(harness, "onionhen.elf");
        harness.Events.Clear();

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.DoesNotContain("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Status == SetupStatus.Warn && line.Message.Contains("update --settings", StringComparison.Ordinal));
        Assert.Contains("[kstuff]\nautoload=false\n", harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Equal(string.Empty, harness.Files.Text("/data/OnionHEN/no_kstuff"));
    }

    [Fact]
    public async Task Upgrading_v090_to_v1_with_settings_restores_kstuff_lite_without_touching_the_switch()
    {
        using var harness = await PreparedAsync("v0.9.0");
        var config = harness.Files.Text("/data/OnionHEN/config.ini");
        var noKstuff = harness.Files.Text("/data/OnionHEN/no_kstuff");
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };
        harness.PinOnionHen("v1.0.0-beta9");
        Stale(harness, "onionhen.elf");
        harness.Events.Clear();

        var report = await Runner(harness, settings: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Contains("local/kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Equal(config, harness.Files.Text("/data/OnionHEN/config.ini"));
        Assert.Equal(noKstuff, harness.Files.Text("/data/OnionHEN/no_kstuff"));
        Assert.DoesNotContain(report.Lines, line => line.Message.Contains("update --settings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrading_to_v1_without_stored_kstuff_lite_points_at_setup()
    {
        using var harness = await PreparedAsync("v0.9.0");
        harness.Stored.RemoveAll(item => item.FileName == "kstuff-lite.elf");
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };
        harness.PinOnionHen("v1.0.0-beta9");
        Stale(harness, "onionhen.elf");
        harness.Events.Clear();

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Status == SetupStatus.Warn && line.Message.Contains("Run setup", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Lines, line => line.Message.Contains("update --settings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retry_after_onionhen_v1_is_current_still_warns_when_autoload_lacks_kstuff()
    {
        using var harness = await PreparedAsync("v0.9.0");
        harness.Autoload = harness.Autoload with
        {
            List = harness.Autoload.List.Replace("local/kstuff-lite,!8000,", string.Empty, StringComparison.Ordinal),
        };
        harness.PinOnionHen("v1.0.0-beta9");
        Stale(harness, "onionhen.elf");
        harness.Events.Clear();
        await Runner(harness).RunAsync(CancellationToken.None);
        harness.Events.Clear();

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.DoesNotContain("kstuff-lite", harness.Autoload.List, StringComparison.Ordinal);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Status == SetupStatus.Warn && line.Message.Contains("update --settings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Current_v1_console_warns_when_autoload_lists_kstuff_after_onionhen()
    {
        using var harness = await PreparedAsync();
        harness.Autoload = harness.Autoload with
        {
            List = "local/elfldr,!6000,local/onionhen,!25000,local/kstuff-lite,!8000,local/ftpsrv",
        };
        harness.Events.Clear();

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Empty(harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "OnionHEN" && line.Status == SetupStatus.Warn && line.Message.Contains("ahead of OnionHEN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrading_payload_manager_aborts_restarted_startup_autoload_without_disabling_it()
    {
        using var harness = await PreparedAsync();
        harness.Version = "0.6.3";
        harness.Consent = true;
        // Before upgrade: boot autoload already finished. After restart: "disabled" while repository_ensure_fresh runs, then "waiting".
        harness.AutoloadRuns.Enqueue(new AutoloadRun("done", 0, "DONE", 7, 7));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("disabled", -1, null, 0, 0));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));
        harness.Events.Clear();

        var report = await Runner(harness, upgradePayloadManager: true)
            .RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(1, harness.AbortAutoloadCalls);
        Assert.True(harness.Autoload.Enabled);
        Assert.Contains("abort_autoload", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "Payload Manager" && line.Status == SetupStatus.Ok);
    }

    [Fact]
    public async Task Upgrading_payload_manager_warns_when_startup_autoload_abort_is_not_confirmed()
    {
        using var harness = await PreparedAsync();
        Stale(harness, "kstuff-lite.elf");
        harness.Version = "0.6.3";
        harness.Consent = true;
        harness.AbortAutoloadSucceeds = false;
        harness.AutoloadRuns.Enqueue(new AutoloadRun("done", 0, "DONE", 7, 7));
        harness.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));
        harness.Events.Clear();

        var report = await Runner(harness, upgradePayloadManager: true).RunAsync(CancellationToken.None);

        Assert.Equal(2, report.ExitCode);
        Assert.Contains(report.Lines, line => line.Component == "Payload Manager" && line.Status == SetupStatus.Fail && line.Message.Contains("could not be confirmed stopped", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Events, e => e.StartsWith("upload:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_fails_fast_when_payload_manager_stops_answering_during_handoff()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        Stale(harness, "shadowmountplus.elf");
        harness.Processes.Add("shadowmountplus.elf");
        harness.Pids[42] = "shadowmountplus.elf";

        var probesAfterLoad = 0;
        harness.OnGetProcessIds = _ =>
        {
            if (!harness.Events.Contains("load:ftpsrv.elf"))
            {
                return Task.FromResult<IReadOnlyDictionary<int, string>?>(harness.Pids.ToDictionary(p => p.Key, p => p.Value));
            }

            probesAfterLoad++;
            return Task.FromResult<IReadOnlyDictionary<int, string>?>(null);
        };

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(2, report.ExitCode);
        Assert.Equal(3, probesAfterLoad);
        Assert.Contains(report.Lines, line => line.Component == "ftpsrv" && line.Status == SetupStatus.Fail && line.Message.Contains("stopped answering", StringComparison.Ordinal));
        Assert.DoesNotContain("load:shadowmountplus.elf", harness.Events);
    }

    [Fact]
    public async Task Manager_loss_during_ftpsrv_recovery_stops_remaining_payload_updates()
    {
        using var harness = await PreparedAsync();
        var elfldrPath = harness.Stored.Single(s => s.FileName == "elfldr.elf").Path!;
        harness.Files.Unreadable.Add(elfldrPath);
        Stale(harness, "shadowmountplus.elf");
        harness.Pids[31] = "ftpsrv.elf";

        harness.OnGetProcessIds = _ =>
            Task.FromResult<IReadOnlyDictionary<int, string>?>(
                harness.Events.Contains("load:ftpsrv.elf")
                    ? null
                    : harness.Pids.ToDictionary(p => p.Key, p => p.Value));

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(2, report.ExitCode);
        Assert.Contains(report.Lines, line => line.Component == "ftpsrv" && line.Status == SetupStatus.Fail && line.Message.Contains("stopped answering", StringComparison.Ordinal));
        Assert.DoesNotContain("upload:shadowmountplus.elf", harness.Events);
        Assert.DoesNotContain("load:shadowmountplus.elf", harness.Events);
    }

    [Fact]
    public async Task Restart_marks_manager_lost_when_process_list_stops_answering_near_deadline()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        Stale(harness, "shadowmountplus.elf");
        harness.Processes.Add("shadowmountplus.elf");
        harness.Pids[42] = "shadowmountplus.elf";

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        var probesAfterLoad = 0;
        harness.OnGetProcessIds = _ =>
        {
            if (!harness.Events.Contains("load:ftpsrv.elf"))
            {
                return Task.FromResult<IReadOnlyDictionary<int, string>?>(harness.Pids.ToDictionary(p => p.Key, p => p.Value));
            }

            probesAfterLoad++;
            if (probesAfterLoad == 1)
            {
                return Task.FromResult<IReadOnlyDictionary<int, string>?>(harness.Pids.ToDictionary(p => p.Key, p => p.Value));
            }

            // Second probe is unreachable and time has reached the scaled handoff deadline.
            time.Advance(TimeSpan.FromMilliseconds(200));
            return Task.FromResult<IReadOnlyDictionary<int, string>?>(null);
        };

        var runner = new UpdateRunner(
            harness.Manifest,
            new UpdateOptions("ps5.test", null) { Restart = true, WaitOverride = TimeSpan.FromMilliseconds(2) },
            new SetupServices(harness.Manager, harness.Artifacts, harness.Files, harness.Probe, harness.Elfldr, harness.VoidShell, new SetupHarness.FakeUi(harness), time));

        var runTask = runner.RunAsync(CancellationToken.None);
        while (!runTask.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(5));
            await Task.Delay(1);
        }

        var report = await runTask;

        Assert.Equal(2, report.ExitCode);
        Assert.Equal(2, probesAfterLoad);
        Assert.Contains(report.Lines, line => line.Component == "ftpsrv" && line.Status == SetupStatus.Fail && line.Message.Contains("stopped answering", StringComparison.Ordinal));
        Assert.DoesNotContain("load:shadowmountplus.elf", harness.Events);
    }

    [Fact]
    public async Task Restart_succeeds_after_transient_process_list_blips_during_handoff()
    {
        using var harness = RunningStaleFtpsrv(await PreparedAsync());
        harness.HandoffPid = 99;

        var blips = 0;
        harness.OnGetProcessIds = _ =>
        {
            if (harness.Events.Contains("load:ftpsrv.elf") && blips < 2)
            {
                blips++;
                return Task.FromResult<IReadOnlyDictionary<int, string>?>(null);
            }

            return Task.FromResult<IReadOnlyDictionary<int, string>?>(harness.Pids.ToDictionary(p => p.Key, p => p.Value));
        };

        var report = await Runner(harness, restart: true).RunAsync(CancellationToken.None);

        Assert.Equal(0, report.ExitCode);
        Assert.Equal(2, blips);
        Assert.Contains(report.Lines, line => line.Component == "ftpsrv" && line.Status == SetupStatus.Ok && line.Message.Contains("handed over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manager_loss_during_ftpsrv_recovery_warns_about_earlier_uploaded_payloads()
    {
        using var harness = await PreparedAsync();
        harness.Ports.Remove(9021);
        // First payload (elfldr) is stale and gets uploaded; a later payload is unreadable over FTP, triggering
        // ftpsrv recovery whose handoff loses Payload Manager.
        Stale(harness, "elfldr.elf");
        var onionPath = harness.Stored.Single(s => s.FileName == "onionhen.elf").Path!;
        harness.Files.Unreadable.Add(onionPath);
        harness.Pids[42] = "ftpsrv.elf";
        harness.PidPayloads[42] = "ftpsrv.elf";
        harness.OnGetProcessIds = _ =>
            Task.FromResult<IReadOnlyDictionary<int, string>?>(
                harness.Events.Contains("load:ftpsrv.elf")
                    ? null
                    : harness.Pids.ToDictionary(p => p.Key, p => p.Value));

        var report = await Runner(harness).RunAsync(CancellationToken.None);

        Assert.Equal(2, report.ExitCode);
        Assert.Contains("upload:elfldr.elf", harness.Events);
        Assert.Contains(report.Lines, line => line.Component == "elfldr" && line.Status == SetupStatus.Warn && line.Message.Contains("stopped answering", StringComparison.Ordinal));
        Assert.Contains(report.Lines, line => line.Component == "ftpsrv" && line.Status == SetupStatus.Fail && line.Message.Contains("stopped answering", StringComparison.Ordinal));
    }
}
