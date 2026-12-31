using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Status;

namespace PS5LM.Companion.Core.Updates;

/// <summary>
/// One console's hash comparison against the pinned manifest. Calls are serialized. After each check the
/// latest <see cref="CompanionStatus"/> is republished with a merged <see cref="CompanionStatus.Updates"/>.
/// </summary>
public sealed class ComponentUpdateService
{
    private readonly SetupManifest _manifest;
    private readonly PS5Options _options;
    private readonly SetupServices _services;
    private readonly CompanionStatusStore _store;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateGate = new();
    private ComponentUpdateSnapshot _snapshot = ComponentUpdateSnapshot.Empty;
    private IReadOnlyList<ComponentUpdate> _live = [];
    private string? _managerVersion;
    private string? _lastKnownManagerVersion;
    private string? _lastKnownVoidShellSemVer;
    private bool _seenLive;
    private TaskCompletionSource _due = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ComponentUpdateService(
        SetupManifest manifest,
        PS5Options options,
        SetupServices services,
        CompanionStatusStore store,
        TimeProvider time)
    {
        _manifest = manifest;
        _options = options;
        _services = services with { Ui = SilentSetupUi.Instance };
        _store = store;
        _time = time;
    }

    public ComponentUpdateSnapshot Snapshot
    {
        get
        {
            lock (_stateGate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>True when a live version changed after the last hash check and a new pass should run soon.</summary>
    public bool IsDue
    {
        get
        {
            lock (_stateGate)
            {
                return _due.Task.IsCompleted;
            }
        }
    }

    /// <summary>
    /// Remembers the latest live flags and requests an early hash check when a previously observed non-empty
    /// version is replaced by a different non-empty version. A timed-out probe that returns null, and the next
    /// poll that recovers the same version, do not schedule a hash check.
    /// </summary>
    public void NoteLive(IReadOnlyList<ComponentUpdate> live, string? managerVersion, string? voidShellSemVer)
    {
        bool request;
        lock (_stateGate)
        {
            _live = live;
            var changed = ObservedVersionChanged(_lastKnownManagerVersion, managerVersion)
                          || ObservedVersionChanged(_lastKnownVoidShellSemVer, voidShellSemVer);
            request = changed && _seenLive && _snapshot.CheckedAt is not null;
            _managerVersion = managerVersion;
            RememberVersion(ref _lastKnownManagerVersion, managerVersion);
            RememberVersion(ref _lastKnownVoidShellSemVer, voidShellSemVer);
            _seenLive = true;
            if (request)
            {
                _due.TrySetResult();
            }
        }
    }

    private static bool ObservedVersionChanged(string? lastKnown, string? observed) =>
        !string.IsNullOrWhiteSpace(observed)
        && !string.IsNullOrWhiteSpace(lastKnown)
        && !string.Equals(lastKnown, observed, StringComparison.Ordinal);

    private static void RememberVersion(ref string? lastKnown, string? observed)
    {
        if (!string.IsNullOrWhiteSpace(observed))
        {
            lastKnown = observed;
        }
    }

    public ComponentUpdateStatus CurrentStatus()
    {
        lock (_stateGate)
        {
            return ComponentUpdates.Merge(_live, _snapshot, PayloadManagerVersion.TryParse(_managerVersion, out _));
        }
    }

    public async Task WaitDueAsync(CancellationToken cancellationToken)
    {
        Task due;
        lock (_stateGate)
        {
            due = _due.Task;
        }

        await due.WaitAsync(cancellationToken);
    }

    public void ClearDue()
    {
        lock (_stateGate)
        {
            if (_due.Task.IsCompleted)
            {
                _due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    public Task<ComponentUpdateStatus> CheckAsync(CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => CheckCoreAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Rewrites the autoload list, countdown and bundled-kstuff switch, then refreshes the published comparison.
    /// Payload and app files are not touched. Callers refuse this while <see cref="BootSettings.IsBusy"/> is true.
    /// </summary>
    public Task<ComponentUpdateStatus> ApplySettingsAsync(CancellationToken cancellationToken) =>
        RunExclusiveAsync(async () =>
        {
            var lines = new List<ReportLine>();
            var inventory = await _services.Manager.ListPayloadsAsync(cancellationToken);
            var resolved = BootSettings.Resolve(_manifest, inventory);

            if (resolved.Count == 0)
            {
                lines.Add(new ReportLine("Autoload", SetupStatus.Warn, "No pinned payloads are stored, so boot settings were not changed. Run setup to install them."));
            }
            else
            {
                await BootSettings.ApplyAsync(
                    _manifest,
                    resolved,
                    _services,
                    _options.FtpPort,
                    new OnionConfigSession(),
                    (component, status, message) => lines.Add(new ReportLine(component, status, message)),
                    cancellationToken,
                    onlyWhenKstuffIsStored: true);
            }
            var status = await CheckCoreAsync(cancellationToken);
            var warnings = Combine(lines, status.Warnings);
            var applyFailure = lines.FirstOrDefault(line => line.Status == SetupStatus.Fail)?.Message;
            if (applyFailure is null && warnings.SequenceEqual(status.Warnings))
            {
                return status;
            }

            SetSnapshot(current => applyFailure is null
                ? current with { Warnings = warnings }
                : current with { Checking = false, Failure = applyFailure, Warnings = warnings });
            return Publish();
        }, cancellationToken);

    private static List<string> Combine(IReadOnlyList<ReportLine> lines, IReadOnlyList<string> checkWarnings)
    {
        var warnings = lines.Where(line => line.Status == SetupStatus.Warn).Select(line => line.Message).Distinct().ToList();
        foreach (var warning in checkWarnings)
        {
            if (warnings.Any(existing => existing.Contains(warning, StringComparison.Ordinal) || warning.Contains(existing, StringComparison.Ordinal)))
            {
                continue;
            }

            warnings.Add(warning);
        }

        return warnings;
    }

    private async Task<ComponentUpdateStatus> RunExclusiveAsync(Func<Task<ComponentUpdateStatus>> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        catch (OperationCanceledException)
        {
            SetSnapshot(current => current with { Checking = false });
            Publish();
            throw;
        }
        catch (Exception ex)
        {
            SetSnapshot(current => current with { Checking = false, Failure = ex.Message, CheckedAt = _time.GetUtcNow() });
            return Publish();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ComponentUpdateStatus> CheckCoreAsync(CancellationToken cancellationToken)
    {
        SetSnapshot(current => current with { Checking = true });
        Publish();

        var options = new UpdateOptions(_options.Host)
        {
            IncludeApps = true,
            IncludeSettings = true,
            CheckOnly = true,
            CheckRunningPayloads = false,
            FtpPort = _options.FtpPort,
            ElfldrPort = _options.ElfldrPort,
            PayloadManagerPort = _options.PayloadManagerBaseAddress().Port,
            VoidShellPort = _options.VoidShellPort,
        };
        var report = await new UpdateRunner(_manifest, options, _services).RunAsync(cancellationToken);
        var failure = report.Lines.FirstOrDefault(line => line.Status == SetupStatus.Fail)?.Message;
        SetSnapshot(current => failure is null
            ? new ComponentUpdateSnapshot(report.Updates, _time.GetUtcNow(), false, null) { Settings = report.Settings, Warnings = report.SettingWarnings }
            : current with { Checking = false, Failure = failure, CheckedAt = _time.GetUtcNow() });
        return Publish();
    }

    private void SetSnapshot(Func<ComponentUpdateSnapshot, ComponentUpdateSnapshot> update)
    {
        lock (_stateGate)
        {
            _snapshot = update(_snapshot);
        }
    }

    private ComponentUpdateStatus Publish()
    {
        var status = CurrentStatus();
        _store.Update(current => current with { Updates = status });
        return status;
    }
}
