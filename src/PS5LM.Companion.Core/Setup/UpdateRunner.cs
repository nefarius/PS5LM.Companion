using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.Core.Setup;

/// <summary>
/// Brings an already prepared console up to the pinned manifest: replaces payloads and extra files whose bytes differ
/// from the pin, and with <see cref="UpdateOptions.IncludeApps"/> an installed PS5LM / PS5LM Plus app that is older
/// than the pin or whose version cannot be read. An app whose content version is newer than the pin is left in place
/// unless <see cref="UpdateOptions.Force"/>. It never installs something that is absent (that is <c>setup</c>'s job).
/// With <see cref="UpdateOptions.IncludeSettings"/> it also rewrites the autoload list, the countdown and OnionHEN's
/// bundled-kstuff switch. Without that option the autoload list is left as it is.
/// </summary>
public sealed class UpdateRunner
{
    private const int MaxPayloadBytes = 256 * 1024 * 1024;
    private const int MaxTextBytes = 4 * 1024 * 1024;
    private const string PayloadStorageRoot = "/data/pldmgr/payloads/";
    private const string ParamSuffix = "sce_sys/param.json";

    // ShadowMountPlus signals the running copy and waits up to 60s (RESTART_WAIT_MAX_US) before naming its own thread.
    private const int SelfReplaceHandoffSeconds = 60;
    private const int HandoffUnreachableLimit = 3;
    private static readonly TimeSpan HandoffProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly SetupManifest _manifest;
    private readonly UpdateOptions _options;
    private readonly SetupServices _services;
    private readonly SetupRunner _setup;
    private readonly List<(ManifestPayload Payload, ManagedPayload Stored, bool Uploaded, string? RunningVersion)> _stillOld = [];
    private readonly List<ManifestApp> _appsToRelaunch = [];
    private readonly List<ComponentUpdate> _updates = [];
    private readonly List<SettingDrift> _settings = [];
    private readonly List<string> _settingWarnings = [];
    private int _pending;
    private bool _managerLost;

    public UpdateRunner(SetupManifest manifest, UpdateOptions options, SetupServices services)
    {
        _manifest = manifest;
        _options = options;
        _services = services;
        _setup = new SetupRunner(manifest, options.ToSetupOptions(), services);
    }

    private bool _ftpsrvRecoveryTried;

    private ISetupUi Ui => _services.Ui;

    public async Task<UpdateReport> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await CheckPayloadManagerAsync(cancellationToken))
            {
                await UpdatePayloadsAsync(cancellationToken);
                if (!_managerLost)
                {
                    await UpdateExtraFilesAsync(cancellationToken);
                    if (_options.IncludeApps)
                    {
                        await UpdateAppsAsync(cancellationToken);
                    }

                    if (_options.IncludeSettings)
                    {
                        await UpdateSettingsAsync(cancellationToken);
                    }

                    // Last: replacing ftpsrv or VoidShell drops connections the steps above still use.
                    await RestartOrWarnAsync(cancellationToken);
                    if (!_managerLost)
                    {
                        await RelaunchAppsAsync(cancellationToken);
                    }
                }
            }
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Add("Update", SetupStatus.Fail, "A request to the console timed out. Steps reported above completed before it.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ConsoleUnreachableException or InvalidDataException or JsonException)
        {
            Add("Update", SetupStatus.Fail, ex.Message);
        }

        return new UpdateReport(_setup.Lines, _options.CheckOnly, _pending, _updates) { Settings = _settings, SettingWarnings = _settingWarnings };
    }

    private async Task<bool> CheckPayloadManagerAsync(CancellationToken cancellationToken)
    {
        Ui.Info($"Checking Payload Manager on {_options.Host}:{_options.PayloadManagerPort}");
        var text = await _services.Manager.GetVersionAsync(cancellationToken);
        if (text is null || !PayloadManagerVersion.TryParse(text, out var running))
        {
            Add("Payload Manager", SetupStatus.Fail, $"Not reachable on port {_options.PayloadManagerPort}. Update only works on a prepared console; run setup first.");
            return false;
        }

        if (!_options.CheckOnly && !await _setup.WaitForBootAutoloadAsync(cancellationToken))
        {
            return false;
        }

        PayloadManagerVersion.TryParse(_manifest.PayloadManager.Version, out var target);
        if (running >= target)
        {
            Add("Payload Manager", SetupStatus.Ok, $"{text} is current.");
            return true;
        }

        if (_options.CheckOnly)
        {
            Pending(PayloadDependencies.ManagerId, "Payload Manager", _manifest.PayloadManager.Version, $"{text} -> {_manifest.PayloadManager.Version}");
            return true;
        }

        return await _setup.UpgradePayloadManagerIfNeededAsync(running, text, cancellationToken);
    }

    private async Task UpdatePayloadsAsync(CancellationToken cancellationToken)
    {
        if (!await _services.Probe.PortOpenAsync(_options.FtpPort, cancellationToken)
            && !await RecoverFtpsrvAsync(ftpAnswers: false, cancellationToken)
            && !await RequireFtpAsync("Payloads", cancellationToken))
        {
            return;
        }

        var inventory = await _services.Manager.ListPayloadsAsync(cancellationToken);
        var uploaded = new List<ManifestPayload>();
        foreach (var payload in _manifest.Payloads)
        {
            var stored = SetupRunner.FindStored(inventory, payload);
            if (stored is null)
            {
                Add(payload.Name, SetupStatus.Warn, "Not stored in Payload Manager. Run setup to install it.");
                continue;
            }

            if (string.IsNullOrEmpty(stored.Path))
            {
                Add(payload.Name, SetupStatus.Warn, "Payload Manager does not report where the file is stored, so it cannot be compared.");
                continue;
            }

            if (!IsPayloadStoragePath(stored.Path))
            {
                Add(payload.Name, SetupStatus.Warn, $"Payload Manager reports '{stored.Path}', which is outside {PayloadStorageRoot}. It was not compared or replaced.");
                continue;
            }

            var remote = await _services.Files.ReadBytesAsync(stored.Path, MaxPayloadBytes, cancellationToken);
            if (remote is not null && Sha256Matches(remote, payload.Sha256))
            {
                await ReportCurrentOrQueueLiveRestartAsync(payload, stored, cancellationToken);
                continue;
            }

            var local = await _services.Artifacts.FetchAsync(payload.Url, payload.Sha256, cancellationToken);
            if (remote is not null && HashEquals(remote, local))
            {
                await ReportCurrentOrQueueLiveRestartAsync(payload, stored, cancellationToken);
                continue;
            }

            // A null read is only "absent" when the folder listing succeeds and does not show the file; a failed
            // listing also looks like absence and must not lead to an upload that overwrites without comparing.
            if (remote is null && !await IsConfirmedAbsentAsync(stored.Path, cancellationToken))
            {
                // The port answers, yet the transfer failed: the ftpsrv bug that answers RETR with 550 while listings
                // still work. Replace ftpsrv once, then read again.
                if (!_ftpsrvRecoveryTried
                    && await IsUnreadableAsync(stored.Path, cancellationToken)
                    && await RecoverFtpsrvAsync(ftpAnswers: true, cancellationToken))
                {
                    remote = await _services.Files.ReadBytesAsync(stored.Path, MaxPayloadBytes, cancellationToken);
                    if (remote is not null && (Sha256Matches(remote, payload.Sha256) || HashEquals(remote, local)))
                    {
                        await ReportCurrentOrQueueLiveRestartAsync(payload, stored, cancellationToken);
                        continue;
                    }
                }

                if (_managerLost)
                {
                    foreach (var pending in uploaded)
                    {
                        Add(
                            pending.Name,
                            SetupStatus.Warn,
                            $"Uploaded {pending.Version}, but Payload Manager stopped answering before it could be launched or verified.");
                    }

                    return;
                }

                if (remote is null)
                {
                    Add(payload.Name, SetupStatus.Warn, UnreadableMessage(stored.Path));
                    continue;
                }
            }

            if (_options.CheckOnly)
            {
                Pending(payload.Id, payload.Name, payload.Version, $"stored file differs from {payload.Version}");
                continue;
            }

            // Decide before uploading: once the file is current a later run would never launch it. Launching a
            // payload that may already run would also leave a second copy that cannot bind its port.
            if (payload.Ready.Port <= 0 && await _services.Manager.GetProcessesAsync(cancellationToken) is null)
            {
                Add(payload.Name, SetupStatus.Warn, $"{payload.Version} was not uploaded: Payload Manager's process list could not be read, so it is unknown whether the old build runs. Run update again.");
                continue;
            }

            Ui.Info($"Uploading {payload.Name} {payload.Version}");
            if (payload.Id.Equals("onionhen", StringComparison.OrdinalIgnoreCase))
            {
                _setup.OnionHenUploaded = true;
            }

            try
            {
                await using var file = File.OpenRead(local);
                await _services.Manager.UploadAsync(payload.UploadName, file, replace: true, cancellationToken);
            }
            catch (IOException ex)
            {
                // Payload Manager cannot overwrite a file that is in use; renaming a new file over it works.
                Ui.Info($"Payload Manager refused the upload ({ex.Message}); replacing {stored.Path} over FTP instead");
                await using var file = File.OpenRead(local);
                await _services.Files.UploadAsync(file, stored.Path + ".part", null, cancellationToken);
                await _services.Files.MoveAsync(stored.Path + ".part", stored.Path, cancellationToken);
            }

            uploaded.Add(payload);
        }

        if (uploaded.Count == 0)
        {
            await WarnIfOnionHenNeedsKstuffInAutoloadAsync(uploaded, cancellationToken);
            return;
        }

        inventory = await _services.Manager.ListPayloadsAsync(cancellationToken);
        var toLaunch = new List<(ManifestPayload, ManagedPayload)>();
        foreach (var payload in uploaded)
        {
            var stored = SetupRunner.FindStored(inventory, payload);
            if (stored is null)
            {
                Add(payload.Name, SetupStatus.Fail, "Payload Manager does not list it after the upload.");
            }
            else if (await _setup.IsReadyAsync(payload, cancellationToken))
            {
                _stillOld.Add((payload, stored, true, null));
            }
            else
            {
                toLaunch.Add((payload, stored));
            }
        }

        await _setup.LaunchPayloadsAsync(toLaunch, cancellationToken);
        foreach (var (payload, _) in toLaunch)
        {
            var ready = await _setup.IsReadyAsync(payload, cancellationToken);
            var note = _setup.LaunchNote(payload.Id);
            Add(
                payload.Name,
                ready ? SetupStatus.Ok : payload.Optional ? SetupStatus.Warn : SetupStatus.Fail,
                ready
                    ? $"Updated to {payload.Version} and running."
                    : $"Uploaded {payload.Version}, but it is not running.{(string.IsNullOrWhiteSpace(note) ? string.Empty : " " + note)}");
        }

        await WarnIfOnionHenNeedsKstuffInAutoloadAsync(uploaded, cancellationToken);
    }

    // A running payload cannot be replaced by launching it again when the new copy cannot bind its port. One with a
    // pid file is stopped through that pid; one that replaces itself (ShadowMountPlus) is launched and then takes over.
    private async Task RestartOrWarnAsync(CancellationToken cancellationToken)
    {
        foreach (var (payload, stored, uploaded, runningVersion) in _stillOld)
        {
            var uploadedNote = uploaded
                ? $"Uploaded {payload.Version}, but the old build is still running. The new one loads at the next autoload or console reboot"
                : $"Stored {payload.Version} is current, but {runningVersion} is still running. The new one loads at the next autoload or console reboot";
            if (!_options.Restart)
            {
                Add(payload.Name, SetupStatus.Warn, uploadedNote + RestartHint(payload));
                continue;
            }

            if (payload.SelfReplacing)
            {
                await ReplaceByHandoffAsync(
                    payload,
                    stored,
                    uploadedNote,
                    cancellationToken,
                    waitUntilListening: payload.Id.Equals("ftpsrv", StringComparison.OrdinalIgnoreCase));
                if (_managerLost)
                {
                    break;
                }

                continue;
            }

            if (payload.PidFile is null)
            {
                Add(payload.Name, SetupStatus.Warn, uploadedNote + RestartHint(payload));
                continue;
            }

            var failure = await TerminateAsync(payload, cancellationToken);
            if (failure is not null)
            {
                Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: {failure}");
                continue;
            }

            await _setup.LaunchPayloadsAsync([(payload, stored)], cancellationToken);
            var ready = await _setup.IsReadyAsync(payload, cancellationToken);
            var note = _setup.LaunchNote(payload.Id);
            Add(
                payload.Name,
                ready ? SetupStatus.Ok : payload.Optional ? SetupStatus.Warn : SetupStatus.Fail,
                ready
                    ? $"Updated to {payload.Version}; the old copy was stopped and the new one is running."
                    : "The old copy was stopped, but the new one did not come up." + (string.IsNullOrWhiteSpace(note) ? string.Empty : " " + note));
        }
    }

    // The new copy finds the running process by name, signals it, and only then takes that name. Wait until the old
    // pids are gone and a new one with the payload's process name exists.
    private async Task<bool> ReplaceByHandoffAsync(ManifestPayload payload, ManagedPayload stored, string uploadedNote, CancellationToken cancellationToken, bool waitUntilListening = false)
    {
        switch (payload.HandoffWhileTitleRuns ? false : await AnyTitleRunningAsync(cancellationToken))
        {
            case true:
                Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: a title is running; {payload.Name} unmounts its titles when it hands over. Close it and run update --restart again.");
                return false;
            case null:
                Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: cannot tell whether a title is running (VoidShell is not reporting it). Start VoidShell and run update --restart again.");
                return false;
        }

        if (payload.Ready.Processes is not { Count: > 0 } names)
        {
            Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: it has no process name to match the running copy against.");
            return false;
        }

        var probeTimeout = _options.WaitOverride is { } fastProbe
            ? TimeSpan.FromMilliseconds(Math.Max(fastProbe.TotalMilliseconds * 5, 25))
            : HandoffProbeTimeout;

        var processes = await ProbeProcessIdsAsync(probeTimeout, cancellationToken);
        if (processes is null)
        {
            Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: Payload Manager's process list could not be read.");
            return false;
        }

        var previous = processes
            .Where(process => names.Contains(process.Value, StringComparer.OrdinalIgnoreCase))
            .Select(process => process.Key)
            .ToHashSet();
        if (previous.Count == 0)
        {
            Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: no running process matches {string.Join(", ", names)}.");
            return false;
        }

        Ui.Info($"Launching {payload.Name} so it can replace the running copy");
        var launch = await _services.Manager.LoadAsync(stored.LaunchTarget, cancellationToken);
        if (!launch.Accepted)
        {
            Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: {launch.Message}");
            return false;
        }

        var timeout = _options.WaitOverride is { } fastTimeout
            ? TimeSpan.FromMilliseconds(Math.Max(fastTimeout.TotalMilliseconds * 40, 200))
            : TimeSpan.FromSeconds(SelfReplaceHandoffSeconds + payload.ReadyTimeoutSeconds);
        var deadline = _services.Time.GetUtcNow() + timeout;
        var handedOver = false;
        var lastProbeAnswered = false;
        var unreachableProbes = 0;

        while (true)
        {
            var now = await ProbeProcessIdsAsync(probeTimeout, cancellationToken);
            if (now is not null)
            {
                lastProbeAnswered = true;
                unreachableProbes = 0;
                if (previous.All(pid => !now.ContainsKey(pid))
                    && now.Any(process => !previous.Contains(process.Key) && names.Contains(process.Value, StringComparer.OrdinalIgnoreCase)))
                {
                    handedOver = true;
                    break;
                }
            }
            else
            {
                lastProbeAnswered = false;
                if (++unreachableProbes >= HandoffUnreachableLimit)
                {
                    _managerLost = true;
                    break;
                }
            }

            if (_services.Time.GetUtcNow() >= deadline)
            {
                if (!lastProbeAnswered)
                {
                    _managerLost = true;
                }

                break;
            }

            await Task.Delay(_options.WaitOverride ?? _options.PollInterval, _services.Time, cancellationToken);
        }

        if (_managerLost)
        {
            Add(
                payload.Name,
                SetupStatus.Fail,
                $"{uploadedNote}. Not restarted: Payload Manager stopped answering while waiting for {payload.Name} to hand over (the console may have panicked or rebooted).");
            return false;
        }

        if (!handedOver)
        {
            Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: the running copy did not hand over.");
            return false;
        }

        // ftpsrv's --restart handoff only. Recovery waits for the port itself and keeps its own report.
        if (waitUntilListening)
        {
            var listening = await _setup.WaitForAsync(
                ct => _setup.IsReadyAsync(payload, ct),
                _options.WaitOverride ?? TimeSpan.FromSeconds(payload.ReadyTimeoutSeconds),
                cancellationToken);
            if (!listening)
            {
                Add(payload.Name, SetupStatus.Warn, $"{uploadedNote}. Not restarted: the new copy is not answering on port {_options.FtpPort}.");
                return false;
            }
        }

        Add(payload.Name, SetupStatus.Ok, $"Updated to {payload.Version}; the running copy handed over to the new one.");
        return true;
    }

    private async Task<IReadOnlyDictionary<int, string>?> ProbeProcessIdsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(timeout, _services.Time);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            return await _services.Manager.GetProcessIdsAsync(probe.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// When the stored file already matches the pin, still notice an older live VoidShell so <c>update --restart</c>
    /// can replace it. Unreachable, unparseable, or current live versions keep the existing "is current" line.
    /// </summary>
    private async Task ReportCurrentOrQueueLiveRestartAsync(ManifestPayload payload, ManagedPayload stored, CancellationToken cancellationToken)
    {
        var running = await GetOutdatedRunningVoidShellAsync(payload, cancellationToken);
        if (running is null)
        {
            Add(payload.Name, SetupStatus.Ok, $"{payload.Version} is current.");
            return;
        }

        if (_options.CheckOnly)
        {
            if (_options.CheckRunningPayloads)
            {
                Pending(payload.Id, payload.Name, payload.Version, $"stored {payload.Version} is current, but {running} is still running");
            }
            else
            {
                Add(payload.Name, SetupStatus.Ok, $"{payload.Version} is current.");
            }

            return;
        }

        _stillOld.Add((payload, stored, false, running));
    }

    /// <summary>The live VoidShell SemVer when it is strictly older than the pin; otherwise null.</summary>
    private async Task<string?> GetOutdatedRunningVoidShellAsync(ManifestPayload payload, CancellationToken cancellationToken)
    {
        if (!payload.Id.Equals(PayloadDependencies.VoidShell, StringComparison.OrdinalIgnoreCase)
            || _services.VoidShell is null)
        {
            return null;
        }

        var snapshot = await _services.VoidShell.ProbeAsync(cancellationToken);
        if (!snapshot.Available
            || !SemanticVersion.TryParse(snapshot.SemVer, out var running)
            || !SemanticVersion.TryParse(payload.Version, out var pinned)
            || running.CompareTo(pinned) >= 0)
        {
            return null;
        }

        return snapshot.SemVer;
    }

    /// <summary>True when a title is in the foreground, false when none is, null when VoidShell cannot say.</summary>
    private async Task<bool?> AnyTitleRunningAsync(CancellationToken cancellationToken)
    {
        if (_services.VoidShell is null)
        {
            return null;
        }

        var snapshot = await _services.VoidShell.ProbeAsync(cancellationToken);
        if (!snapshot.Available || !snapshot.RunningKnown)
        {
            return null;
        }

        return snapshot.ActiveTitleId is { Length: > 0 };
    }

    private static string RestartHint(ManifestPayload payload) =>
        payload.PidFile is not null || payload.SelfReplacing
            ? "; run update --restart to replace it now."
            : ". update --restart cannot replace it while it runs.";

    /// <summary>Stops the running copy; returns why it could not, or null when it is gone.</summary>
    private async Task<string?> TerminateAsync(ManifestPayload payload, CancellationToken cancellationToken)
    {
        var text = await _services.Files.ReadTextAsync(payload.PidFile!, 64, cancellationToken);
        if (text is null || !int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 1)
        {
            return $"{payload.PidFile} is missing or has no pid.";
        }

        var processes = await _services.Manager.GetProcessIdsAsync(cancellationToken);
        if (processes is null || !processes.TryGetValue(pid, out var name))
        {
            return $"pid {pid} from {payload.PidFile} is not running.";
        }

        // A payload started through elfldr shows up as the loader's generic "payload.elf", not under its own file name.
        var names = new[] { "payload.elf", payload.UploadName, payload.Id + ".elf" };
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase) || name is "pldmgr.elf" or "elfldr.elf" or "mini-syscore.elf")
        {
            return $"pid {pid} from {payload.PidFile} is '{name}', which is not this payload's process.";
        }

        Ui.Info($"Stopping {payload.Name} (pid {pid})");
        if (!await _services.Manager.KillProcessAsync(pid, cancellationToken))
        {
            return $"Payload Manager could not stop pid {pid}.";
        }

        var gone = await _setup.WaitForAsync(async ct => !await _setup.IsReadyAsync(payload, ct), _options.WaitOverride ?? TimeSpan.FromSeconds(10), cancellationToken);
        return gone ? null : $"pid {pid} was stopped but {payload.Name} still answers, so another copy runs (the pid file can name a copy that failed to start).";
    }

    private async Task UpdateExtraFilesAsync(CancellationToken cancellationToken)
    {
        var files = _manifest.Payloads.Where(p => p.Files is { Count: > 0 }).SelectMany(p => p.Files!.Select(f => (Payload: p, File: f))).ToList();
        if (files.Count == 0 || !await RequireFtpAsync("Extra files", cancellationToken))
        {
            return;
        }

        foreach (var (payload, file) in files)
        {
            var label = $"{payload.Name} file";
            var remote = await _services.Files.ReadBytesAsync(file.Target, MaxPayloadBytes, cancellationToken);
            if (remote is not null && Sha256Matches(remote, file.Sha256))
            {
                Add(label, SetupStatus.Ok, $"{file.Target} is current.");
                continue;
            }

            var local = await _services.Artifacts.FetchAsync(file.Url, file.Sha256, cancellationToken);
            if (remote is not null && HashEquals(remote, local))
            {
                Add(label, SetupStatus.Ok, $"{file.Target} is current.");
                continue;
            }

            if (remote is null && await IsUnreadableAsync(file.Target, cancellationToken))
            {
                Add(label, SetupStatus.Warn, UnreadableMessage(file.Target));
                continue;
            }

            if (remote is null)
            {
                Add(label, SetupStatus.Warn, $"{file.Target} is missing. Run setup to place it.");
                continue;
            }

            if (_options.CheckOnly)
            {
                Pending(payload.Id, payload.Name, payload.Version, $"{file.Target} differs from the pin");
                continue;
            }

            Ui.Info($"Uploading {file.Target}");
            await using (var stream = File.OpenRead(local))
            {
                await _services.Files.UploadAsync(stream, file.Target + ".part", null, cancellationToken);
            }

            await _services.Files.MoveAsync(file.Target + ".part", file.Target, cancellationToken);
            Add(label, SetupStatus.Ok, $"Replaced {file.Target}.");
        }
    }

    private async Task UpdateAppsAsync(CancellationToken cancellationToken)
    {
        var apps = _manifest.Apps.Where(a => _options.AppId is null || a.Id.Equals(_options.AppId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (apps.Count == 0)
        {
            Add("App", SetupStatus.Fail, $"Unknown app '{_options.AppId}'. Choose {string.Join(" or ", _manifest.Apps.Select(a => a.Id))}.");
            return;
        }

        if (!await RequireFtpAsync("App", cancellationToken))
        {
            return;
        }

        foreach (var app in apps)
        {
            var installed = await _services.Files.ReadTextAsync($"/data/homebrew/{app.TitleId}/{ParamSuffix}", MaxTextBytes, cancellationToken);
            if (installed is null && !await _services.Files.FileExistsAsync($"/data/homebrew/{app.TitleId}/{ParamSuffix}", cancellationToken))
            {
                // With an explicit --variant the person expects it to be there.
                Add(app.Name, _options.AppId is null ? SetupStatus.Ok : SetupStatus.Warn, "Not installed; nothing to update. Run setup to install it.");
                continue;
            }

            if (installed is null)
            {
                Add(app.Name, SetupStatus.Warn, UnreadableMessage($"/data/homebrew/{app.TitleId}/{ParamSuffix}"));
                continue;
            }

            var wanted = await ReadArchiveParamAsync(app, cancellationToken);
            if (wanted is null)
            {
                Add(app.Name, SetupStatus.Fail, "The download has no sce_sys/param.json.");
                continue;
            }

            if (SetupRunner.ReadTitleId(wanted) is not { } archiveTitle || !archiveTitle.Equals(app.TitleId, StringComparison.Ordinal))
            {
                Add(app.Name, SetupStatus.Fail, $"The download's param.json names title '{SetupRunner.ReadTitleId(wanted) ?? "(none)"}', expected {app.TitleId}. Nothing was changed.");
                continue;
            }

            if (installed.Trim() == wanted.Trim())
            {
                Add(app.Name, SetupStatus.Ok, $"{app.Version} is current.");
                continue;
            }

            // A newer app is not a downgrade, and the dashboard does not flag it. A version that cannot be
            // read still falls through to the param.json comparison.
            if (!_options.Force && IsNewerThanPin(installed, app.Version))
            {
                Add(app.Name, SetupStatus.Warn, NewerAppMessage(installed, app.Version));
                continue;
            }

            if (_options.CheckOnly)
            {
                Pending(app.Id, app.Name, app.Version, $"installed build differs from {app.Version}");
                continue;
            }

            var closed = false;
            switch (await RunStateAsync(app, cancellationToken))
            {
                case AppRunState.Running when !_options.RestartApps:
                    Add(app.Name, SetupStatus.Warn, $"{app.TitleId} is running; close it and run update again, or run update --apps --restart-apps. Nothing was changed.");
                    continue;
                case AppRunState.Running:
                    switch (await TryCloseRunningAppAsync(app, cancellationToken))
                    {
                        case AppCloseAttempt.Failed:
                            continue;
                        case AppCloseAttempt.Closed:
                            closed = true;
                            break;
                    }

                    break;
                case AppRunState.NotRunning:
                    break;
                default:
                    Add(app.Name, SetupStatus.Warn, $"Cannot tell whether {app.TitleId} is running (VoidShell is not reporting it). Start VoidShell and run update again. Nothing was changed.");
                    continue;
            }

            if (await _setup.InstallAppAsync(app, cancellationToken) == SetupRunner.AppInstall.Copied)
            {
                await _setup.RefreshVoidShellLibraryAsync(app, cancellationToken);
                if (closed)
                {
                    _appsToRelaunch.Add(app);
                }
            }
            else if (closed)
            {
                Add(app.Name, SetupStatus.Warn, $"{app.Name} was closed for the update, but the new build was not installed. Start it again after the console is updated.");
            }
        }
    }

    /// <summary>
    /// Asks the running app to quit through its command file and waits until VoidShell reports that it has exited.
    /// <see cref="AppCloseAttempt.Failed"/> means the app was left running or the running state became unknown;
    /// the caller then skips the overwrite. <see cref="AppCloseAttempt.AlreadyStopped"/> means it exited on its own
    /// between the first check and the close, so the overwrite can proceed without a later relaunch.
    /// </summary>
    private async Task<AppCloseAttempt> TryCloseRunningAppAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PS5Variant>(app.Id, ignoreCase: true, out var variant) || VariantProfile.For(variant) is not { } profile)
        {
            Add(app.Name, SetupStatus.Warn, $"Cannot close {app.TitleId}: unknown app id '{app.Id}'. Nothing was changed.");
            return AppCloseAttempt.Failed;
        }

        await using var address = await _services.Files.HoldAddressAsync(cancellationToken);
        switch (await RunStateAsync(app, cancellationToken))
        {
            case AppRunState.NotRunning:
                return AppCloseAttempt.AlreadyStopped;
            case AppRunState.Running:
                break;
            default:
                Add(app.Name, SetupStatus.Warn, $"Cannot tell whether {app.TitleId} is running (VoidShell is not reporting it). Start VoidShell and run update again. Nothing was changed.");
                return AppCloseAttempt.Failed;
        }

        var installation = await InstallationDetector.DetectAsync(_services.Files, profile.Variant, cancellationToken);
        if (installation.StateRoot is not { } root)
        {
            Add(app.Name, SetupStatus.Warn, $"{installation.Message ?? $"{app.Name} has not created its state folder yet."} Close it and run update again. Nothing was changed.");
            return AppCloseAttempt.Failed;
        }

        if (await ConsoleCommandGate.IsPendingAsync(_services.Files, root, cancellationToken))
        {
            Add(app.Name, SetupStatus.Warn, $"A previous command for {app.Name} has not been picked up yet. Nothing was changed.");
            return AppCloseAttempt.Failed;
        }

        var path = $"{root.FtpPath}/{VariantProfile.QuitCommandFile}";
        Ui.Info($"Closing {app.Name} before updating it");

        var publishing = false;
        var taken = false;
        var withdrawn = false;
        try
        {
            if (!await ConsoleCommandGate.WriteAtomicAsync(_services.Files, path, "quit\n", cancellationToken, () => publishing = true))
            {
                Add(app.Name, SetupStatus.Warn, $"A previous command for {app.Name} has not been picked up yet. Nothing was changed.");
                return AppCloseAttempt.Failed;
            }

            var pickupWait = _options.WaitOverride ?? TimeSpan.FromSeconds(20);
            var poll = _options.WaitOverride ?? TimeSpan.FromSeconds(1);
            var deadline = _services.Time.GetUtcNow() + pickupWait;
            while (true)
            {
                await Task.Delay(poll, _services.Time, cancellationToken);
                if (!await _services.Files.FileExistsAsync(path, cancellationToken))
                {
                    taken = true;
                    break;
                }

                if (_services.Time.GetUtcNow() >= deadline)
                {
                    break;
                }
            }
        }
        catch (ConsoleUnreachableException) when (publishing && !cancellationToken.IsCancellationRequested)
        {
            // A failed rename may still have published quit. Report the cleanup outcome on the original peer.
        }
        finally
        {
            if (publishing && !taken)
            {
                withdrawn = await WithdrawQuitAsync(path);
            }
        }

        if (!taken)
        {
            var message = withdrawn
                ? $"Could not confirm that {app.Name} took the quit request. The quit file is no longer present. Nothing was changed."
                : $"Could not confirm withdrawal of the quit request. Check {path} on the console before launching {app.Name} again. Nothing was changed.";
            Add(app.Name, SetupStatus.Warn, message);
            return AppCloseAttempt.Failed;
        }

        var exited = await _setup.WaitForAsync(
            async ct => await RunStateAsync(app, ct) == AppRunState.NotRunning,
            _options.WaitOverride ?? TimeSpan.FromSeconds(30),
            cancellationToken);
        if (!exited)
        {
            Add(app.Name, SetupStatus.Warn, $"{app.Name} took the quit request but is still running. Nothing was changed.");
            return AppCloseAttempt.Failed;
        }

        Add(app.Name, SetupStatus.Ok, $"Closed {app.Name} so it can be updated.");
        return AppCloseAttempt.Closed;
    }

    private enum AppCloseAttempt
    {
        Failed,
        AlreadyStopped,
        Closed,
    }

    private async Task<bool> WithdrawQuitAsync(string path)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5), _services.Time);
        try
        {
            await _services.Files.DeleteAsync(path, cleanup.Token);
            return !await _services.Files.FileExistsAsync(path, cleanup.Token);
        }
        catch (Exception ex) when (ex is ConsoleUnreachableException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Relaunches each app this run closed, after payload restarts so VoidShell and ShadowMountPlus are on the new builds.</summary>
    private async Task RelaunchAppsAsync(CancellationToken cancellationToken)
    {
        foreach (var app in _appsToRelaunch)
        {
            if (_services.VoidShell is null)
            {
                Add(app.Name, SetupStatus.Warn, $"{app.Name} was updated, but VoidShell is not available to launch it again.");
                continue;
            }

            if (!await WaitForListedTitleAsync(app, cancellationToken))
            {
                Add(app.Name, SetupStatus.Warn, $"{app.Name} was updated, but VoidShell does not list {app.TitleId} yet, so it was not launched again.");
                continue;
            }

            Ui.Info($"Launching {app.Name} again");
            var launch = await _services.VoidShell.LaunchAsync(app.TitleId, cancellationToken);
            if (!launch.Dispatched || !launch.Accepted)
            {
                Add(app.Name, SetupStatus.Warn, $"{app.Name} was updated, but VoidShell could not launch it again: {launch.Message}");
                continue;
            }

            var detail = launch.AlreadyRunning
                ? $"{app.Name} was already running after the update."
                : launch.Confirmed
                    ? $"Launched {app.Name} again after the update."
                    : $"Queued {app.Name} again after the update; VoidShell did not confirm the launch.";
            Add(app.Name, SetupStatus.Ok, detail);
        }
    }

    private async Task<bool> WaitForListedTitleAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (await TitleListedAsync(app.TitleId, cancellationToken))
        {
            return true;
        }

        if (_manifest.Payloads.Any(payload => payload.Id == "voidshell")
            && await _services.Probe.PortOpenAsync(_options.VoidShellPort, cancellationToken)
            && await _services.Probe.PostAsync(_options.VoidShellPort, "/api/rescan", cancellationToken))
        {
            Ui.Info("Asked VoidShell to rescan its library");
        }

        return await _setup.WaitForAsync(
            ct => TitleListedAsync(app.TitleId, ct),
            _options.WaitOverride ?? TimeSpan.FromSeconds(30),
            cancellationToken);
    }

    private async Task<bool> TitleListedAsync(string titleId, CancellationToken cancellationToken)
    {
        if (_services.VoidShell is null)
        {
            return false;
        }

        var snapshot = await _services.VoidShell.ProbeAsync(cancellationToken);
        return snapshot.Available && snapshot.InstalledTitleIds.Any(id => id.Equals(titleId, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<string?> ReadArchiveParamAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        var zipPath = await _services.Artifacts.FetchAsync(app.Url, app.Sha256, cancellationToken);
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries
            .Where(e => e.FullName.EndsWith(ParamSuffix, StringComparison.Ordinal) && e.FullName.Count(c => c == '/') <= 2)
            .OrderBy(e => e.FullName.Length)
            .FirstOrDefault();
        if (entry is null)
        {
            return null;
        }

        using var reader = new StreamReader(entry.Open());
        return await reader.ReadToEndAsync(cancellationToken);
    }

    /// <summary>
    /// Whether VoidShell reports this title as running. A truncated id that fits more than one installed variant
    /// is <see cref="AppRunState.RunningVariantUnknown"/>, so a shared <c>quit</c> file is not written for the wrong app.
    /// </summary>
    private async Task<AppRunState> RunStateAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (_services.VoidShell is null)
        {
            return AppRunState.Unknown;
        }

        var snapshot = await _services.VoidShell.ProbeAsync(cancellationToken);
        var status = AppControlEvaluator.Evaluate([snapshot]);
        return status.Apps.FirstOrDefault(item => item.TitleId.Equals(app.TitleId, StringComparison.OrdinalIgnoreCase))?.State
            ?? AppRunState.Unknown;
    }

    // Nothing can be compared while FTP is down, and a dead ftpsrv is what the update is for. Payload Manager does not
    // need FTP: put the pinned build in place without comparing and launch it (a new copy also kills a hung old one).
    private async Task<bool> RecoverFtpsrvAsync(bool ftpAnswers, CancellationToken cancellationToken)
    {
        var payload = _manifest.Payloads.FirstOrDefault(p => p.Id == "ftpsrv" && p.Ready.Port > 0);
        if (payload is null || _options.CheckOnly)
        {
            return false;
        }

        var stored = SetupRunner.FindStored(await _services.Manager.ListPayloadsAsync(cancellationToken), payload);
        if (stored is null)
        {
            return false;
        }

        _ftpsrvRecoveryTried = true;
        Ui.Info(ftpAnswers
            ? $"{payload.Name} answers on port {_options.FtpPort} but fails transfers; uploading and launching {payload.Version} without comparing"
            : $"{payload.Name} is not answering on port {_options.FtpPort}; uploading and launching {payload.Version} without comparing");
        try
        {
            var local = await _services.Artifacts.FetchAsync(payload.Url, payload.Sha256, cancellationToken);
            try
            {
                await using var file = File.OpenRead(local);
                await _services.Manager.UploadAsync(payload.UploadName, file, replace: true, cancellationToken);
            }
            catch (IOException ex) when (ftpAnswers && !string.IsNullOrEmpty(stored.Path) && IsPayloadStoragePath(stored.Path))
            {
                // Payload Manager cannot overwrite a file that is in use; renaming a new file over it works (as in the normal upload).
                Ui.Info($"Payload Manager refused the upload ({ex.Message}); replacing {stored.Path} over FTP instead");
                await using var file = File.OpenRead(local);
                await _services.Files.UploadAsync(file, stored.Path + ".part", null, cancellationToken);
                await _services.Files.MoveAsync(stored.Path + ".part", stored.Path, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ConsoleUnreachableException)
        {
            Add(payload.Name, SetupStatus.Warn, $"{payload.Name} could not be replaced: {ex.Message}. A hung ftpsrv that holds its file needs another recovery method: reboot the console.");
            return false;
        }

        stored = SetupRunner.FindStored(await _services.Manager.ListPayloadsAsync(cancellationToken), payload);
        if (stored is null)
        {
            return false;
        }

        if (ftpAnswers)
        {
            // The old copy still holds the port: the new one takes over by name, as in update --restart.
            // A failed handoff is final. A successful one still has to be listening before the caller reads over FTP.
            if (!await ReplaceByHandoffAsync(payload, stored, $"Uploaded {payload.Version}, but the old build is still running", cancellationToken))
            {
                return false;
            }

            var listening = await _setup.WaitForAsync(
                ct => _setup.IsReadyAsync(payload, ct),
                _options.WaitOverride ?? TimeSpan.FromSeconds(payload.ReadyTimeoutSeconds),
                cancellationToken);
            if (!listening)
            {
                Add(payload.Name, SetupStatus.Fail, $"The new {payload.Name} took over, but it is not answering on port {_options.FtpPort}.");
            }

            return listening;
        }

        await _setup.LaunchPayloadsAsync([(payload, stored)], cancellationToken);
        var ready = await _setup.IsReadyAsync(payload, cancellationToken);
        Add(
            payload.Name,
            ready ? SetupStatus.Ok : SetupStatus.Fail,
            ready ? $"Was not answering; {payload.Version} is uploaded and running." : $"Uploaded {payload.Version}, but it is not answering.");
        return ready;
    }

    private async Task<bool> RequireFtpAsync(string component, CancellationToken cancellationToken)
    {
        if (await _services.Probe.PortOpenAsync(_options.FtpPort, cancellationToken))
        {
            return true;
        }

        Add(component, SetupStatus.Fail, $"ftpsrv is not answering on port {_options.FtpPort}, so nothing could be compared.");
        return false;
    }

    // The path is data from the console's HTTP service; only ever write under Payload Manager's own storage.
    private static bool IsPayloadStoragePath(string path) =>
        path.StartsWith(PayloadStorageRoot, StringComparison.Ordinal)
        && path.Length > PayloadStorageRoot.Length
        && !path.EndsWith('/')
        && path[PayloadStorageRoot.Length..].Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");

    /// <summary>
    /// A null read is ambiguous: the file may be missing, over the limit, or the download may have failed (ftpsrv
    /// answers some transfers with 550 and the client sees no exception). Only a file that is listed but not
    /// readable says nothing about the stored version.
    /// </summary>
    private async Task<bool> IsUnreadableAsync(string path, CancellationToken cancellationToken) =>
        await _services.Files.FileExistsAsync(path, cancellationToken);

    // TryListAsync is null when the listing fails; an empty successful listing means the stored file is gone.
    private async Task<bool> IsConfirmedAbsentAsync(string path, CancellationToken cancellationToken)
    {
        var entries = await _services.Files.TryListAsync(path[..path.LastIndexOf('/')], cancellationToken);
        return entries is not null && entries.All(entry => entry.Name != path[(path.LastIndexOf('/') + 1)..]);
    }

    private static bool IsNewerThanPin(string installedParam, string pinnedTag) =>
        AppVersion.TryParseParam(installedParam, out var running)
        && AppVersion.TryParseTag(pinnedTag, out var pinned)
        && running.CompareTo(pinned) > 0;

    private static string NewerAppMessage(string installedParam, string pinnedTag)
    {
        var installed = AppVersion.TryParseParam(installedParam, out var running) ? AppVersion.Format(running) : "build";
        return $"Installed {installed} is newer than pinned {pinnedTag}. Nothing was changed. Run update --apps --force to replace it.";
    }

    private static string UnreadableMessage(string path) =>
        $"Could not read {path} over FTP, so it was not compared or replaced. Run update again.";

    private static bool Sha256Matches(byte[] remote, string expectedHex) =>
        string.Equals(Convert.ToHexStringLower(SHA256.HashData(remote)), expectedHex, StringComparison.OrdinalIgnoreCase);

    private static bool HashEquals(byte[] remote, string localPath)
    {
        using var stream = File.OpenRead(localPath);
        return SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(remote));
    }

    private async Task UpdateSettingsAsync(CancellationToken cancellationToken)
    {
        if (_options.CheckOnly)
        {
            var outcome = await BootSettings.CheckAsync(_manifest, _services, _options.FtpPort, cancellationToken);
            foreach (var line in outcome.Lines)
            {
                Add(line.Component, line.Status, line.Message);
                if (line.Status == SetupStatus.Warn)
                {
                    _settingWarnings.Add(line.Message);
                }
            }

            foreach (var drift in outcome.Drift)
            {
                _settings.Add(drift);
                _pending++;
                Add(drift.Name, SetupStatus.Warn, drift.Detail);
            }

            return;
        }

        var inventory = await _services.Manager.ListPayloadsAsync(cancellationToken);
        var resolved = new List<(ManifestPayload Payload, ManagedPayload Stored)>();
        foreach (var payload in _manifest.Payloads)
        {
            if (SetupRunner.FindStored(inventory, payload) is { } stored)
            {
                resolved.Add((payload, stored));
            }
        }

        if (resolved.Count == 0)
        {
            Add("Autoload", SetupStatus.Warn, "No pinned payloads are stored, so boot settings were not changed. Run setup to install them.");
            return;
        }

        await BootSettings.ApplyAsync(
            _manifest,
            resolved,
            _services,
            _options.FtpPort,
            new OnionConfigSession(),
            Add,
            cancellationToken,
            onlyWhenKstuffIsStored: true,
            uploadedOnionHen: _setup.OnionHenUploaded);
    }

    private async Task WarnIfOnionHenNeedsKstuffInAutoloadAsync(List<ManifestPayload> uploaded, CancellationToken cancellationToken)
    {
        if (_options.IncludeSettings || _options.CheckOnly)
        {
            return;
        }

        var inventory = await _services.Manager.ListPayloadsAsync(cancellationToken);
        var onionPin = _manifest.Payloads.FirstOrDefault(payload =>
            payload.Id.Equals(BootSettings.OnionHenPayloadId, StringComparison.OrdinalIgnoreCase));
        var storedOnion = onionPin is null ? null : SetupRunner.FindStored(inventory, onionPin);
        if (storedOnion is null)
        {
            return;
        }

        var mode = await BootSettings.ResolveOnionHenKstuffModeAsync(
            _manifest,
            storedOnion,
            _services,
            _options.FtpPort,
            cancellationToken,
            uploaded.Any(payload => payload.Id.Equals(BootSettings.OnionHenPayloadId, StringComparison.OrdinalIgnoreCase)));
        var unverifiedElf = mode == OnionHenKstuffMode.Unverified;
        if (!ShouldWarnKstuffAutoloadForOnionHen(mode, _manifest))
        {
            return;
        }

        var autoload = await _services.Manager.GetAutoloadAsync(cancellationToken);
        if (autoload is { Enabled: true } && KstuffPrecedesOnionHen(autoload.List))
        {
            return;
        }

        var kstuff = _manifest.Payloads.FirstOrDefault(payload =>
            payload.Id.Equals(BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase));
        var kstuffStored = kstuff is not null && SetupRunner.FindStored(inventory, kstuff) is not null;
        var message = unverifiedElf
            ? kstuffStored
                ? "Could not verify the stored OnionHEN ELF over FTP. If it is v1.0 or newer, kstuff-lite must appear in the autoload list before OnionHEN. Boot settings are not rewritten while the file is unreadable; restore FTP read access so update can verify or replace OnionHEN, then run update --settings (or Fix settings on the dashboard) before rebooting."
                : "Could not verify the stored OnionHEN ELF over FTP. If it is v1.0 or newer, kstuff-lite is required and is not stored. Run setup to install it before rebooting."
            : kstuffStored
                ? "OnionHEN v1.0 or newer does not bundle kstuff. kstuff-lite is not enabled in the autoload list ahead of OnionHEN. Run update --settings (or Fix settings on the dashboard) before rebooting."
                : "OnionHEN v1.0 or newer does not bundle kstuff. kstuff-lite is not stored. Run setup to install it before rebooting.";
        Add("OnionHEN", SetupStatus.Warn, message);
        _settingWarnings.Add(message);
    }

    internal static bool ShouldWarnKstuffAutoloadForOnionHen(OnionHenKstuffMode mode, SetupManifest manifest) =>
        mode == OnionHenKstuffMode.ExternalRequired
        || (mode == OnionHenKstuffMode.Unverified
            && BootSettings.ClassifyManifest(manifest) == OnionHenKstuffMode.ExternalRequired);

    private static bool KstuffPrecedesOnionHen(string? list)
    {
        var ids = (list ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(entry => !entry.StartsWith('!'))
            .Select(AutoloadListBuilder.PayloadId)
            .ToList();
        var kstuff = ids.FindIndex(id => string.Equals(id, BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase));
        var onion = ids.FindIndex(id => string.Equals(id, BootSettings.OnionHenPayloadId, StringComparison.OrdinalIgnoreCase));
        return kstuff >= 0 && (onion < 0 || kstuff < onion);
    }

    private void Pending(string id, string name, string pinned, string detail)
    {
        _pending++;
        var existing = _updates.FindIndex(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            var current = _updates[existing];
            if (!current.Detail.Contains(detail, StringComparison.Ordinal))
            {
                _updates[existing] = current with { Detail = current.Detail + "; " + detail };
            }
        }
        else
        {
            _updates.Add(new ComponentUpdate(id, name, pinned, detail));
        }

        Add(name, SetupStatus.Warn, "Update available: " + detail + ".");
    }

    private void Add(string component, SetupStatus status, string message) => _setup.Add(component, status, message);
}
