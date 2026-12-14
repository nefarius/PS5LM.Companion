using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Core;

public sealed class PayloadManagerRestartTests
{
    private static readonly ManifestPayloadManager Pinned = new("0.6.3", "0.5.0", "pldmgr_v0.6.3.elf", "https://example.test/pldmgr_v0.6.3.elf", "abc");

    private sealed class Console : IPayloadManagerAdmin, IConsoleProbe, IProcessControl, IElfldrSender, IArtifactStore
    {
        public bool PortOpen { get; set; } = true;

        public bool ShutdownWorks { get; set; }

        public bool ProcessApi { get; set; } = true;

        public bool KillWorks { get; set; } = true;

        public bool ExitsAfterListing { get; set; }

        public bool ElfldrWorks { get; set; } = true;

        public bool NewManagerAnswers { get; set; } = true;

        public bool ElfldrAccepts { get; set; } = true;

        public bool FetchWorks { get; set; } = true;

        public Task<bool> AcceptsAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ElfldrAccepts);
        }

        public bool Started { get; private set; }

        public List<int> Killed { get; } = [];

        public List<string> Sent { get; } = [];

        public Task<string?> GetVersionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(Started && NewManagerAnswers ? "0.6.3" : null);
        }

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (!ShutdownWorks)
            {
                throw new IOException("stuck");
            }

            PortOpen = false;
            return Task.CompletedTask;
        }

        public Action? OnPortCheck { get; set; }

        public Task<bool> PortOpenAsync(int port, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var open = PortOpen;
            OnPortCheck?.Invoke();
            return Task.FromResult(open);
        }

        public Task<IReadOnlyList<RemoteProcess>?> ListAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ExitsAfterListing)
            {
                PortOpen = false;
            }

            return Task.FromResult<IReadOnlyList<RemoteProcess>?>(ProcessApi ? [new(1, "init"), new(77, "pldmgr_v0.6.3.el"), new(90, "ftpsrv.elf")] : null);
        }

        public Action? OnKill { get; set; }

        public Task<bool> KillAsync(int pid, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Killed.Add(pid);
            OnKill?.Invoke();
            if (KillWorks)
            {
                PortOpen = false;
            }

            return Task.FromResult(KillWorks);
        }

        public Task SendAsync(string filePath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ElfldrWorks)
            {
                throw new IOException("refused");
            }

            Sent.Add(filePath);
            Started = true;
            PortOpen = true;
            return Task.CompletedTask;
        }

        public Task<string> FetchAsync(string url, string sha256, CancellationToken cancellationToken) =>
            FetchWorks ? Task.FromResult("cache/" + sha256) : throw new IOException("offline");

        public Task<IReadOnlyList<ManagedPayload>> ListPayloadsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UploadAsync(string fileName, Stream content, bool replace, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PayloadLaunchResult> LoadAsync(string target, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlySet<string>?> GetProcessesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, string>?> GetProcessIdsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> KillProcessAsync(int pid, CancellationToken cancellationToken) => throw new NotSupportedException();

        public AutoloadConfig? Autoload { get; set; } = new(false, string.Empty);

        public Queue<AutoloadRun?> AutoloadRuns { get; } = new();

        public int AbortAutoloadCalls { get; private set; }

        public bool AbortAutoloadSucceeds { get; set; } = true;

        public Task<AutoloadConfig?> GetAutoloadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Autoload);
        }

        public Task<AutoloadRun?> GetAutoloadRunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AutoloadRuns.Count == 0)
            {
                return Task.FromResult<AutoloadRun?>(null);
            }

            var run = AutoloadRuns.Count == 1 ? AutoloadRuns.Peek() : AutoloadRuns.Dequeue();
            return Task.FromResult(run);
        }

        public Task<bool> AbortAutoloadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AbortAutoloadCalls++;
            if (AutoloadRuns.Count > 0 && AutoloadRuns.Peek() is { InProgress: true } current)
            {
                AutoloadRuns.Clear();
                AutoloadRuns.Enqueue(new AutoloadRun("aborted", -1, null, current.Done, current.Total));
            }

            return Task.FromResult(AbortAutoloadSucceeds);
        }

        public Task SetAutoloadAsync(bool enabled, string list, int delaySeconds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HtmlAsync(int port, string path, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> PostAsync(int port, string path, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static PayloadManagerRestartService Service(Console console, bool elfldrListening = true, bool withProcesses = true)
    {
        var options = new PS5Options { Host = "ps5" };
        var time = TimeProvider.System;
        var status = new CompanionStatusService(
            options,
            ConsoleFixtures.PS5LMInstalled(),
            new FakeLlamaProbe(),
            new FakeSensorProbe(),
            new FakePayloadCatalog(),
            new FakeElfldrProbe { Listening = elfldrListening },
            new LoadTracker(time),
            time);
        var recovery = new PayloadManagerRecovery(console, console, withProcesses ? console : null, console, console, Pinned);
        return new PayloadManagerRestartService(options, recovery, new FakeElfldrProbe { Listening = elfldrListening }, status, new CompanionStatusStore(), time)
        {
            WaitOverride = TimeSpan.FromMilliseconds(5),
        };
    }

    [Fact]
    public async Task A_manager_that_exits_on_request_is_replaced_without_killing_anything()
    {
        var console = new Console { ShutdownWorks = true };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Empty(console.Killed);
        Assert.Equal(["cache/abc"], console.Sent);
    }

    [Fact]
    public async Task A_stuck_manager_is_killed_through_voidshell_by_its_process_name()
    {
        var console = new Console();

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Equal([77], console.Killed);
        Assert.True(console.Started);
    }

    [Fact]
    public async Task A_closed_port_skips_the_stop_and_just_starts_the_manager()
    {
        var console = new Console { PortOpen = false };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Empty(console.Killed);
    }

    [Fact]
    public async Task Without_the_process_api_a_stuck_manager_points_at_update()
    {
        var console = new Console { ProcessApi = false };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("update", result.Message, StringComparison.Ordinal);
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task Without_voidshell_a_stuck_manager_is_not_replaced()
    {
        var console = new Console();

        var result = await Service(console, withProcesses: false).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task A_port_that_stays_open_after_the_kill_is_reported()
    {
        var console = new Console { KillWorks = false };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("Reboot", result.Message, StringComparison.Ordinal);
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task A_manager_that_exits_between_the_listing_and_the_kill_continues_the_recovery()
    {
        var console = new Console { KillWorks = false, ExitsAfterListing = true };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Equal(["cache/abc"], console.Sent);
    }

    [Fact]
    public async Task Elfldr_down_is_refused_before_anything_is_stopped()
    {
        var console = new Console();

        var result = await Service(console, elfldrListening: false).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("elfldr", result.Message, StringComparison.Ordinal);
        Assert.Empty(console.Killed);
    }

    [Fact]
    public async Task A_pin_that_cannot_be_fetched_is_refused_before_anything_is_stopped()
    {
        var console = new Console { FetchWorks = false, ShutdownWorks = true };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("could not be fetched", result.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was stopped", result.Message, StringComparison.Ordinal);
        Assert.True(console.PortOpen);
        Assert.Empty(console.Killed);
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task An_elfldr_that_closes_connections_at_once_is_refused_before_anything_is_stopped()
    {
        var console = new Console { ElfldrAccepts = false, ShutdownWorks = true };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("Nothing was stopped", result.Message, StringComparison.Ordinal);
        Assert.True(console.PortOpen);
        Assert.Empty(console.Killed);
        Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task A_new_manager_that_never_answers_is_a_failure()
    {
        var console = new Console { NewManagerAnswers = false };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("did not answer", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_elfldr_send_failure_is_reported_after_the_stop()
    {
        var console = new Console { ElfldrWorks = false };

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
        Assert.Contains("elfldr failed", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_console_without_recovery_support_says_so()
    {
        var options = new PS5Options { Host = "ps5" };
        var status = new CompanionStatusService(
            options, ConsoleFixtures.PS5LMInstalled(), new FakeLlamaProbe(), new FakeSensorProbe(), new FakePayloadCatalog(),
            new FakeElfldrProbe(), new LoadTracker(TimeProvider.System), TimeProvider.System);

        var result = await new PayloadManagerRestartService(options, null, new FakeElfldrProbe(), status, new CompanionStatusStore(), TimeProvider.System)
            .RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Unavailable, result.Outcome);
    }

    [Fact]
    public async Task Restart_aborts_startup_autoload_after_the_manager_comes_back()
    {
        var console = new Console
        {
            ShutdownWorks = true,
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 10, DelayReported: true),
        };
        // Payload Manager serves /version before repository_ensure_fresh() finishes and pldmgr_autoload_start() runs.
        console.AutoloadRuns.Enqueue(new AutoloadRun("disabled", -1, null, 0, 0));
        console.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Equal(1, console.AbortAutoloadCalls);
        Assert.True(console.Autoload!.Enabled);
    }

    [Fact]
    public async Task Restart_warns_when_startup_autoload_abort_is_not_confirmed()
    {
        var console = new Console
        {
            ShutdownWorks = true,
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 10, DelayReported: true),
        };
        console.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));
        console.AbortAutoloadSucceeds = false;

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Contains("could not be confirmed stopped", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restart_warns_when_startup_autoload_aborted_after_entries_already_ran()
    {
        var console = new Console
        {
            ShutdownWorks = true,
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 0, DelayReported: true),
        };
        console.AutoloadRuns.Enqueue(new AutoloadRun("aborted", 0, null, 1, 7));

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Contains("could not be confirmed stopped", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restart_warns_when_executing_autoload_aborts_with_completed_entries()
    {
        var console = new Console
        {
            ShutdownWorks = true,
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 0, DelayReported: true),
        };
        console.AutoloadRuns.Enqueue(new AutoloadRun("executing", 0, "local/kstuff-lite", 1, 7));

        var result = await Service(console).RestartAsync(CancellationToken.None);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Equal(1, console.AbortAutoloadCalls);
        Assert.Contains("could not be confirmed stopped", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Caller_cancellation_after_voidshell_kill_still_launches_replacement_and_aborts_autoload()
    {
        using var cts = new CancellationTokenSource();
        var console = new Console
        {
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 10, DelayReported: true),
            OnKill = () => cts.Cancel(),
        };
        console.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));

        var result = await Service(console).RestartAsync(cts.Token);

        Assert.Equal(OperationOutcome.Completed, result.Outcome);
        Assert.Equal([77], console.Killed);
        Assert.Equal(["cache/abc"], console.Sent);
        Assert.Equal(1, console.AbortAutoloadCalls);
    }

    [Fact]
    public async Task Caller_cancellation_before_stopping_leaves_console_untouched()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var console = new Console();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(console).RestartAsync(cts.Token));

        Assert.Empty(console.Killed);
        Assert.Empty(console.Sent);
        Assert.True(console.PortOpen);
    }

    [Fact]
    public async Task Caller_cancellation_after_closed_port_check_cancels_before_sending_to_elfldr()
    {
        using var cts = new CancellationTokenSource();
        var console = new Console
        {
            PortOpen = false,
            Autoload = new AutoloadConfig(true, "local/elfldr,!6000,local/kstuff-lite", 10, DelayReported: true),
            OnPortCheck = () => cts.Cancel(),
        };
        console.AutoloadRuns.Enqueue(new AutoloadRun("waiting", 10, null, 0, 7));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(console).RestartAsync(cts.Token));

        Assert.Empty(console.Killed);
        Assert.Empty(console.Sent);
        Assert.Equal(0, console.AbortAutoloadCalls);
    }
}
