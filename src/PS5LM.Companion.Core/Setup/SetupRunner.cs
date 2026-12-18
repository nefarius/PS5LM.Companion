using System.IO.Compression;
using System.Text.Json;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Setup;

/// <summary>
/// Brings a console that only runs Payload Manager to a working PS5LM host: upgrades the manager when asked,
/// uploads and autoloads the pinned payloads, launches them, places their extra files, switches off OnionHEN's
/// bundled kstuff when the stored build still loads one, allow-lists the app in OnionHEN, installs PS5LM or
/// PS5LM Plus for ShadowMountPlus, and finishes
/// with a reachability report.
/// Every step is safe to repeat. An app that is already installed is kept, even when its build differs from the pin;
/// <c>update --apps</c> is the upgrade. <see cref="SetupOptions.Force"/> still replaces it.
/// </summary>
public sealed class SetupRunner(SetupManifest manifest, SetupOptions options, SetupServices services)
{
    /// <summary>Shortest Payload Manager countdown setup leaves in place. A longer one already set is kept.</summary>
    public const int MinimumAutoloadDelaySeconds = BootSettings.MinimumAutoloadDelaySeconds;

    private const string OnionHenPayloadId = BootSettings.OnionHenPayloadId;
    private const string ShadowMountLogPath = "/data/shadowmount/debug.log";
    private const string HomebrewRoot = "/data/homebrew";
    private const string StagingRoot = "/data/ps5lm-companion/staging";
    private const int MaxTextBytes = 4 * 1024 * 1024;

    private readonly List<ReportLine> _lines = [];
    private readonly Dictionary<string, string> _notes = new(StringComparer.OrdinalIgnoreCase);
    private readonly OnionConfigSession _onionConfig = new();
    internal bool OnionHenUploaded { get; set; }
    internal IReadOnlyList<ReportLine> Lines => _lines;

    private ISetupUi Ui => services.Ui;

    public async Task<SetupReport> RunAsync(CancellationToken cancellationToken)
    {
        ManifestApp? app = null;
        if (!options.SkipApp)
        {
            app = manifest.Apps.FirstOrDefault(a => a.Id.Equals(options.AppId, StringComparison.OrdinalIgnoreCase));
            if (app is null)
            {
                Add("App", SetupStatus.Fail, $"Unknown app '{options.AppId}'. Choose {string.Join(" or ", manifest.Apps.Select(a => a.Id))}, or skip the app.");
                return new SetupReport(_lines);
            }
        }

        try
        {
            if (!await EnsurePayloadManagerAsync(cancellationToken))
            {
                return new SetupReport(_lines);
            }

            var resolved = await UploadPayloadsAsync(cancellationToken);
            await LaunchPinnedAsync(resolved, cancellationToken);
            await PlaceExtraFilesAsync(resolved, cancellationToken);
            if (app is not null)
            {
                await AllowAppInOnionHenAsync(app, cancellationToken);
                var install = await InstallAppAsync(app, cancellationToken);
                if (install == AppInstall.Copied)
                {
                    // A ShadowMountPlus that never started cannot register the title. The rescan still runs when it
                    // did start and the wait simply timed out.
                    if (await WaitForShadowMountAsync(app, cancellationToken) != ShadowMountWait.NotRunning)
                    {
                        await RefreshVoidShellLibraryAsync(app, cancellationToken);
                    }
                }
                else if (install == AppInstall.Unchanged)
                {
                    await CheckExistingRegistrationAsync(app, cancellationToken);
                }
            }

            await FinalCheckAsync(cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Add("Setup", SetupStatus.Fail, "A request to the console timed out. Steps reported above completed before it.");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ConsoleUnreachableException or InvalidDataException or JsonException)
        {
            Add("Setup", SetupStatus.Fail, ex.Message);
        }

        return new SetupReport(_lines);
    }

    /// <summary>Downloads every artifact in the manifest and checks its hash. No console is involved.</summary>
    public static async Task<bool> VerifyManifestAsync(SetupManifest manifest, IArtifactStore store, ISetupUi ui, CancellationToken cancellationToken)
    {
        var ok = true;
        foreach (var (label, url, sha256) in manifest.Artifacts())
        {
            try
            {
                await store.FetchAsync(url, sha256, cancellationToken);
                ui.Info($"OK    {label}");
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException)
            {
                ok = false;
                ui.Info($"FAIL  {label}: {ex.Message}");
            }
        }

        return ok;
    }

    // Step 1 (and 1a): Payload Manager must answer, and be 0.6.x or newer.
    internal async Task<bool> EnsurePayloadManagerAsync(CancellationToken cancellationToken)
    {
        Ui.Info($"Checking Payload Manager on {options.Host}:{options.PayloadManagerPort}");
        var text = await services.Manager.GetVersionAsync(cancellationToken);
        if (text is null || !PayloadManagerVersion.TryParse(text, out var running))
        {
            Add("Payload Manager", SetupStatus.Fail, $"Not reachable on port {options.PayloadManagerPort}. Start Payload Manager from the console's autoloader and run setup again.");
            return false;
        }

        if (!await WaitForBootAutoloadAsync(cancellationToken))
        {
            return false;
        }

        return await UpgradePayloadManagerIfNeededAsync(running, text, cancellationToken);
    }

    internal async Task<bool> UpgradePayloadManagerIfNeededAsync(Version running, string text, CancellationToken cancellationToken)
    {
        var wanted = manifest.PayloadManager;
        PayloadManagerVersion.TryParse(wanted.Version, out var target);
        PayloadManagerVersion.TryParse(wanted.MinimumVersion, out var minimum);
        if (running >= target)
        {
            Ui.Info($"Payload Manager {text} is current.");
            return true;
        }

        var required = running < minimum;
        var consent = options.UpgradePayloadManager
            || (Ui.CanPrompt && Ui.Confirm($"Payload Manager {text} is older than {wanted.Version}. Upgrade it now?"));
        if (!consent)
        {
            if (required)
            {
                Add("Payload Manager", SetupStatus.Fail, $"Version {text} is older than {wanted.MinimumVersion}, which setup needs. Run again with --upgrade-payload-manager.");
                return false;
            }

            Add("Payload Manager", SetupStatus.Warn, $"Version {text} is older than {wanted.Version}. Run with --upgrade-payload-manager to update it.");
            return true;
        }

        return await new PayloadManagerUpgrade(manifest, options, services, Add, Notify).RunAsync(running, target, cancellationToken);
    }

    // The boot list can still be counting down or sending payloads. Launching over that is how a second kstuff gets sent.
    internal async Task<bool> WaitForBootAutoloadAsync(CancellationToken cancellationToken)
    {
        var run = await services.Manager.GetAutoloadRunAsync(cancellationToken);
        NoteUnrecognized(run);
        if (run is not { InProgress: true })
        {
            return true;
        }

        var announced = "";
        Announce(run);
        var budget = options.Wait(options.BootAutoloadTimeout);
        var covered = CountdownAllowance(run.RemainingSeconds);
        var started = services.Time.GetUtcNow();
        var deadline = started + budget + TimeSpan.FromSeconds(covered);
        var finished = false;
        while (true)
        {
            var next = await services.Manager.GetAutoloadRunAsync(cancellationToken);
            NoteUnrecognized(next);
            if (next is { InProgress: false })
            {
                finished = true;
                break;
            }

            // A missing read is not a finished list. Keep polling until one says so, or the deadline passes.
            if (next is { InProgress: true })
            {
                // A countdown reported after the first read still has to fit. A smaller later value does not shorten the wait.
                var allowance = CountdownAllowance(next.RemainingSeconds);
                if (allowance > covered)
                {
                    deadline += TimeSpan.FromSeconds(allowance - covered);
                    covered = allowance;
                }

                Announce(next);
            }

            if (services.Time.GetUtcNow() >= deadline)
            {
                break;
            }

            await Task.Delay(options.WaitOverride ?? options.PollInterval, services.Time, cancellationToken);
        }

        if (finished)
        {
            return true;
        }

        var seconds = Math.Max(1, (int)Math.Ceiling((deadline - started).TotalSeconds));
        Add(
            "Autoload",
            SetupStatus.Fail,
            $"Payload Manager's boot autoload was still running after {seconds} s, so nothing was launched. Let it finish or abort it in Payload Manager, then run again.");
        return false;

        void Announce(AutoloadRun current)
        {
            var key = (current.State ?? "") + "\n" + (current.Current ?? "");
            if (key == announced)
            {
                return;
            }

            announced = key;
            Ui.Info($"Payload Manager's boot autoload is running ({Describe(current)}). Waiting for it to finish.");
        }
    }

    private static string Describe(AutoloadRun run)
    {
        var parts = new List<string>();
        if ((run.State is null or "countdown" or "waiting") && run.RemainingSeconds > 0)
        {
            parts.Add($"countdown {run.RemainingSeconds} s");
        }
        else if (run.State is "waiting")
        {
            parts.Add("waiting");
        }

        if (!string.IsNullOrWhiteSpace(run.Current))
        {
            parts.Add($"{run.Done} of {run.Total}, {run.Current}");
        }

        return parts.Count == 0 ? run.State ?? "running" : string.Join(" | ", parts);
    }

    /// <summary>Payload Manager stores a countdown of 0 through 3600 seconds. Anything outside that does not extend the wait.</summary>
    internal static int CountdownAllowance(int remainingSeconds) => Math.Clamp(remainingSeconds, 0, 3600);

    private bool _notedUnrecognizedAutoload;

    private void NoteUnrecognized(AutoloadRun? run)
    {
        if (_notedUnrecognizedAutoload || run is not { Understood: false })
        {
            return;
        }

        _notedUnrecognizedAutoload = true;
        var detail = string.IsNullOrWhiteSpace(run.State)
            ? "it named neither a state nor a countdown"
            : "state '" + run.State + "'";
        Ui.Info($"Payload Manager's autoload status was not recognized ({detail}). This run will not wait for it.");
    }

    // Steps 2 and 3: diff the manager's list against the manifest and upload what is missing.
    private async Task<List<(ManifestPayload Payload, ManagedPayload Stored)>> UploadPayloadsAsync(CancellationToken cancellationToken)
    {
        var inventory = await services.Manager.ListPayloadsAsync(cancellationToken);
        var missing = manifest.Payloads.Where(p => options.Force || FindStored(inventory, p) is null).ToList();
        if (missing.Any(payload => payload.Id.Equals(OnionHenPayloadId, StringComparison.OrdinalIgnoreCase)))
        {
            OnionHenUploaded = true;
        }
        Ui.Info(missing.Count == 0
            ? "All payloads are already stored in Payload Manager."
            : $"Missing in Payload Manager: {string.Join(", ", missing.Select(p => p.Name))}");
        foreach (var payload in missing)
        {
            Ui.Info($"Uploading {payload.Name} {payload.Version}");
            var path = await services.Artifacts.FetchAsync(payload.Url, payload.Sha256, cancellationToken);
            await using var file = File.OpenRead(path);
            await services.Manager.UploadAsync(payload.UploadName, file, replace: options.Force, cancellationToken);
        }

        if (missing.Count > 0)
        {
            inventory = await services.Manager.ListPayloadsAsync(cancellationToken);
        }

        var resolved = new List<(ManifestPayload, ManagedPayload)>();
        foreach (var payload in manifest.Payloads)
        {
            if (FindStored(inventory, payload) is { } stored)
            {
                resolved.Add((payload, stored));
            }
            else
            {
                _notes[payload.Id] = "Payload Manager does not list it after the upload.";
            }
        }

        return resolved;
    }

    // elfldr and ftpsrv do not need kstuff, and ftpsrv is what makes the OnionHEN config readable. Everything else
    // waits until a kstuff is actually running. The autoload list is written after that decision, so it cannot name
    // kstuff-lite while a v0.9.x OnionHEN would also load its bundled copy. v1.x never bundles kstuff.
    private async Task LaunchPinnedAsync(List<(ManifestPayload Payload, ManagedPayload Stored)> resolved, CancellationToken cancellationToken)
    {
        var early = resolved.Where(item => IsEarlyPayload(item.Payload.Id)).ToList();
        var rest = resolved.Where(item => !IsEarlyPayload(item.Payload.Id) && !IsKstuff(item.Payload.Id)).ToList();
        var kstuff = resolved.FirstOrDefault(item => IsKstuff(item.Payload.Id));
        if (!await LaunchPayloadsAsync(early, cancellationToken))
        {
            return;
        }

        if (!manifest.Payloads.Any(payload => IsKstuff(payload.Id)))
        {
            await LaunchPayloadsAsync(rest, cancellationToken);
            await ApplyBootAsync(resolved, cancellationToken);
            return;
        }

        await LaunchWithExternalKstuffAsync(kstuff, rest, resolved, cancellationToken);
    }

    private async Task LaunchWithExternalKstuffAsync(
        (ManifestPayload Payload, ManagedPayload Stored) kstuff,
        List<(ManifestPayload Payload, ManagedPayload Stored)> rest,
        List<(ManifestPayload Payload, ManagedPayload Stored)> resolved,
        CancellationToken cancellationToken)
    {
        var onionAt = rest.FindIndex(item => item.Payload.Id.Equals(OnionHenPayloadId, StringComparison.OrdinalIgnoreCase));
        var beforeOnion = onionAt < 0 ? rest : rest.Take(onionAt).ToList();
        var fromOnion = onionAt < 0 ? [] : rest.Skip(onionAt).ToList();
        var afterOnion = fromOnion.Skip(1).ToList();
        var onionStored = resolved.FirstOrDefault(item => item.Payload.Id.Equals(OnionHenPayloadId, StringComparison.OrdinalIgnoreCase)).Stored;
        var mode = await BootSettings.ResolveOnionHenKstuffModeAsync(
            manifest, onionStored, services, options.FtpPort, cancellationToken, OnionHenUploaded);

        if (mode == OnionHenKstuffMode.ExternalRequired)
        {
            await LaunchWhenOnionHenNeedsExternalKstuffAsync(kstuff, beforeOnion, fromOnion, resolved, cancellationToken);
            return;
        }

        if (kstuff.Payload is null)
        {
            await KstuffReadyForHenAsync([], beforeOnion.Concat(fromOnion).ToList(), cancellationToken);
            await ApplyBootAsync(resolved, cancellationToken);
            return;
        }

        if (!await services.Probe.PortOpenAsync(options.FtpPort, cancellationToken))
        {
            await ApplyBootAsync(resolved, cancellationToken);
            SkipAfterKstuff(fromOnion, "OnionHEN's bundled kstuff is not confirmed off, so OnionHEN and the payloads after it were not launched.");
            NoteSkipped(beforeOnion, "kstuff is not active, so VoidShell was not launched.");
            return;
        }

        var config = await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, MaxTextBytes, cancellationToken);
        if (config is not null)
        {
            await ApplyBootAsync(resolved, cancellationToken);
            if (!await IsReadyAsync(kstuff.Payload, cancellationToken))
            {
                await LaunchPayloadsAsync([kstuff], cancellationToken);
            }

            if (!await KstuffReadyForHenAsync([kstuff], fromOnion, cancellationToken))
            {
                NoteSkipped(beforeOnion, "kstuff is not active, so VoidShell was not launched.");
                return;
            }

            await LaunchPayloadsAsync(beforeOnion.Concat(fromOnion).ToList(), cancellationToken);
            return;
        }

        if (await IsReadyAsync(kstuff.Payload, cancellationToken))
        {
            await LaunchPayloadsAsync(beforeOnion, cancellationToken);
            SkipAfterKstuff(
                fromOnion,
                "kstuff-lite is already running and /data/OnionHEN/config.ini does not exist, so OnionHEN and the payloads after it were not launched. Reboot the console, then run setup again.");
            await ApplyBootAsync(resolved, cancellationToken);
            return;
        }

        // OnionHEN is what creates config.ini on a fresh console. Without it, that wait cannot succeed, so the
        // external kstuff is launched directly and the rest of this run follows once that process is up.
        bool ready;
        if (fromOnion.Count > 0)
        {
            await LaunchPayloadsAsync([fromOnion[0]], cancellationToken);
            ready = await WaitForAsync(
                async token => await IsReadyAsync(kstuff.Payload, token)
                    && await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, MaxTextBytes, token) is not null,
                options.Wait(options.OnionConfigTimeout),
                cancellationToken);
        }
        else
        {
            await LaunchPayloadsAsync([kstuff], cancellationToken);
            ready = await IsReadyAsync(kstuff.Payload, cancellationToken);
        }

        if (!ready)
        {
            Ui.Info(await IsReadyAsync(kstuff.Payload, cancellationToken)
                ? "OnionHEN's bundled kstuff stays on for this boot."
                : "kstuff did not start, so VoidShell was not launched.");
        }

        await ApplyBootAsync(resolved, cancellationToken);
        if (!await IsReadyAsync(kstuff.Payload, cancellationToken))
        {
            NoteSkipped(beforeOnion.Concat(afterOnion).ToList(), "kstuff is not active, so it was not launched.");
            return;
        }

        await LaunchPayloadsAsync(beforeOnion.Concat(afterOnion).ToList(), cancellationToken);
    }

    private async Task LaunchWhenOnionHenNeedsExternalKstuffAsync(
        (ManifestPayload Payload, ManagedPayload Stored) kstuff,
        List<(ManifestPayload Payload, ManagedPayload Stored)> beforeOnion,
        List<(ManifestPayload Payload, ManagedPayload Stored)> fromOnion,
        List<(ManifestPayload Payload, ManagedPayload Stored)> resolved,
        CancellationToken cancellationToken)
    {
        if (kstuff.Payload is not null && !await IsReadyAsync(kstuff.Payload, cancellationToken))
        {
            await LaunchPayloadsAsync([kstuff], cancellationToken);
        }

        if (!await KstuffReadyForHenAsync(kstuff.Payload is null ? [] : [kstuff], fromOnion, cancellationToken, bundled: false))
        {
            NoteSkipped(beforeOnion, "kstuff is not active, so VoidShell was not launched.");
            await ApplyBootAsync(resolved, cancellationToken);
            return;
        }

        await LaunchPayloadsAsync(beforeOnion.Concat(fromOnion).ToList(), cancellationToken);
        if (await services.Probe.PortOpenAsync(options.FtpPort, cancellationToken)
            && await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, MaxTextBytes, cancellationToken) is null)
        {
            await WaitForAsync(
                async token => await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, MaxTextBytes, token) is not null,
                options.Wait(options.OnionConfigTimeout),
                cancellationToken);
        }

        await ApplyBootAsync(resolved, cancellationToken);
    }

    private Task ApplyBootAsync(List<(ManifestPayload Payload, ManagedPayload Stored)> resolved, CancellationToken cancellationToken) =>
        BootSettings.ApplyAsync(manifest, resolved, services, options.FtpPort, _onionConfig, Add, cancellationToken, uploadedOnionHen: OnionHenUploaded);

    private static bool IsEarlyPayload(string id) =>
        id.Equals("elfldr", StringComparison.OrdinalIgnoreCase) || id.Equals("ftpsrv", StringComparison.OrdinalIgnoreCase);

    private static bool IsKstuff(string id) => id.Equals(BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase);

    // False when the manifest requires kstuff-lite and it did not resolve, or the resolved copy is not ready.
    // A manifest without kstuff-lite is unaffected.
    private async Task<bool> KstuffReadyForHenAsync(
        List<(ManifestPayload Payload, ManagedPayload Stored)> beforeHen,
        List<(ManifestPayload Payload, ManagedPayload Stored)> fromHen,
        CancellationToken cancellationToken,
        bool bundled = true)
    {
        if (!manifest.Payloads.Any(payload => payload.Id.Equals(BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var suffix = bundled
            ? ", so OnionHEN and the payloads after it were not launched. Bundled kstuff stays off."
            : ", so OnionHEN and the payloads after it were not launched.";
        var kstuff = beforeHen.Concat(fromHen).FirstOrDefault(item => item.Payload.Id.Equals(BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase)).Payload;
        if (kstuff is null)
        {
            var why = _notes.GetValueOrDefault(BootSettings.KstuffPayloadId);
            var detail = string.IsNullOrWhiteSpace(why) ? "kstuff-lite did not resolve" : "kstuff-lite did not resolve (" + why + ")";
            SkipAfterKstuff(fromHen, detail + suffix);
            return false;
        }

        if (await IsReadyAsync(kstuff, cancellationToken))
        {
            return true;
        }

        var reason = _notes.GetValueOrDefault(BootSettings.KstuffPayloadId);
        var unready = string.IsNullOrWhiteSpace(reason) ? "kstuff-lite is not ready" : "kstuff-lite is not ready (" + reason + ")";
        SkipAfterKstuff(fromHen, unready + suffix);
        return false;
    }

    private void SkipAfterKstuff(List<(ManifestPayload Payload, ManagedPayload Stored)> fromHen, string detail)
    {
        Ui.Info(detail);
        Add("Launch", SetupStatus.Fail, detail);
        foreach (var (payload, _) in fromHen)
        {
            _notes[payload.Id] = detail;
        }
    }

    private void NoteSkipped(List<(ManifestPayload Payload, ManagedPayload Stored)> payloads, string detail)
    {
        foreach (var (payload, _) in payloads)
        {
            _notes[payload.Id] = detail;
        }
    }

    // Step 5: load in order, skipping what already runs. False when elfldr did not come up, so the caller does not send the rest.
    internal async Task<bool> LaunchPayloadsAsync(List<(ManifestPayload Payload, ManagedPayload Stored)> resolved, CancellationToken cancellationToken)
    {
        for (var i = 0; i < resolved.Count; i++)
        {
            var (payload, stored) = resolved[i];
            if (await IsReadyAsync(payload, cancellationToken))
            {
                Ui.Info($"{payload.Name} is already running.");
                continue;
            }

            var refusal = await KstuffGuard.RefusalAsync(payload, manifest, services, options.FtpPort, cancellationToken, OnionHenUploaded);
            if (refusal is not null)
            {
                Ui.Info(refusal);
                if (payload.Id.Equals(OnionHenPayloadId, StringComparison.OrdinalIgnoreCase))
                {
                    for (var j = i; j < resolved.Count; j++)
                    {
                        _notes[resolved[j].Payload.Id] = refusal;
                    }

                    Add("Launch", SetupStatus.Fail, refusal);
                    return true;
                }

                _notes[payload.Id] = refusal;
                continue;
            }

            Ui.Info($"Launching {payload.Name}");
            var launch = await services.Manager.LoadAsync(stored.LaunchTarget, cancellationToken);
            var isElfldr = payload.Id.Equals("elfldr", StringComparison.OrdinalIgnoreCase);
            if (!launch.Accepted)
            {
                _notes[payload.Id] = isElfldr
                    ? PayloadDependencies.ElfldrBootstrap(options.ElfldrPort) + " (" + launch.Message + ")"
                    : launch.Message;
                if (isElfldr)
                {
                    Ui.Info("elfldr did not start; the other payloads cannot be launched without it.");
                    return false;
                }

                continue;
            }

            var timeout = options.Wait(TimeSpan.FromSeconds(payload.ReadyTimeoutSeconds));
            if (!await WaitForAsync(ct => IsReadyAsync(payload, ct), timeout, cancellationToken))
            {
                _notes[payload.Id] = $"Launched, but not ready after {payload.ReadyTimeoutSeconds} s.";
                if (isElfldr)
                {
                    return false;
                }

                continue;
            }

            if (payload.DelayAfterMs > 0)
            {
                Ui.Info($"Waiting {payload.DelayAfterMs / 1000.0:0.#} s for {payload.Name} to settle");
                await Task.Delay(options.Wait(TimeSpan.FromMilliseconds(payload.DelayAfterMs)), services.Time, cancellationToken);
            }
        }

        return true;
    }

    // Step 5b: files that belong to a payload but travel over FTP.
    private async Task PlaceExtraFilesAsync(List<(ManifestPayload Payload, ManagedPayload Stored)> resolved, CancellationToken cancellationToken)
    {
        foreach (var payload in resolved.Select(r => r.Payload).Where(p => p.Files is { Count: > 0 }))
        {
            foreach (var file in payload.Files!)
            {
                var label = $"{payload.Name} file";
                if (!await WaitForAsync(ct => services.Probe.PortOpenAsync(options.FtpPort, ct), options.Wait(TimeSpan.FromSeconds(20)), cancellationToken))
                {
                    Add(label, SetupStatus.Fail, $"ftpsrv is not answering on port {options.FtpPort}, so {file.Target} was not placed.");
                    continue;
                }

                var path = await services.Artifacts.FetchAsync(file.Url, file.Sha256, cancellationToken);
                var size = new FileInfo(path).Length;
                var split = file.Target.LastIndexOf('/');
                var directory = file.Target[..split];
                var name = file.Target[(split + 1)..];
                var existing = (await services.Files.ListAsync(directory, cancellationToken)).FirstOrDefault(e => !e.IsDirectory && e.Name == name);
                if (!options.Force && existing?.Size == size)
                {
                    Add(label, SetupStatus.Ok, $"{file.Target} is already there.");
                    continue;
                }

                Ui.Info($"Uploading {file.Target}");
                await using (var stream = File.OpenRead(path))
                {
                    await services.Files.UploadAsync(stream, file.Target + ".part", null, cancellationToken);
                }

                await services.Files.MoveAsync(file.Target + ".part", file.Target, cancellationToken);
                Add(label, SetupStatus.Ok, $"Placed {file.Target}.");
            }
        }
    }

    // Step 7: let the app write /data/PS5LM when OnionHEN is the HEN.
    private async Task AllowAppInOnionHenAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (!await services.Probe.PortOpenAsync(options.FtpPort, cancellationToken))
        {
            Add("OnionHEN allow-list", SetupStatus.Warn, $"ftpsrv is not answering, so {BootSettings.OnionConfigPath} was not checked.");
            return;
        }

        var text = await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, MaxTextBytes, cancellationToken);
        if (text is null)
        {
            Add("OnionHEN allow-list", SetupStatus.Warn, $"{BootSettings.OnionConfigPath} does not exist yet. Run setup again once OnionHEN has started, or add {app.TitleId} to exact_title_ids in [app_jailbreak] yourself.");
            return;
        }

        var edit = OnionHenConfigEditor.AllowTitle(text, app.TitleId);
        switch (edit.Status)
        {
            case AllowListStatus.Added:
                await WriteOnionConfigAsync(text, edit.Text, cancellationToken);
                Add("OnionHEN allow-list", SetupStatus.Ok, $"Added {app.TitleId} to exact_title_ids (backup: config.ini.bak).");
                break;
            case AllowListStatus.AlreadyPresent:
                Add("OnionHEN allow-list", SetupStatus.Ok, $"{app.TitleId} is already allowed.");
                break;
            default:
                Add("OnionHEN allow-list", SetupStatus.Warn, $"Could not edit {BootSettings.OnionConfigPath} ({edit.Status}). Add {app.TitleId} to exact_title_ids in [app_jailbreak] by hand.");
                break;
        }
    }

    /// <summary>The first edit in a run keeps the file as it was; a later edit does not replace that backup.</summary>
    private Task WriteOnionConfigAsync(string previous, string updated, CancellationToken cancellationToken) =>
        _onionConfig.WriteAsync(services.Files, previous, updated, cancellationToken);

    // Step 8: copy the app into the folder ShadowMountPlus scans.
    internal async Task<AppInstall> InstallAppAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (!await services.Probe.PortOpenAsync(options.FtpPort, cancellationToken))
        {
            Add(app.Name, SetupStatus.Fail, $"ftpsrv is not answering on port {options.FtpPort}, so the app cannot be installed.");
            return AppInstall.Failed;
        }

        var zipPath = await services.Artifacts.FetchAsync(app.Url, app.Sha256, cancellationToken);
        using var zip = ZipFile.OpenRead(zipPath);
        const string ParamSuffix = "sce_sys/param.json";
        var param = zip.Entries
            .Where(e => e.FullName.EndsWith(ParamSuffix, StringComparison.Ordinal) && e.FullName.Count(c => c == '/') <= 2)
            .OrderBy(e => e.FullName.Length)
            .FirstOrDefault();
        if (param is null)
        {
            Add(app.Name, SetupStatus.Fail, "The download has no sce_sys/param.json.");
            return AppInstall.Failed;
        }

        var root = param.FullName[..^ParamSuffix.Length];
        var files = zip.Entries
            .Where(e => e.FullName.StartsWith(root, StringComparison.Ordinal) && !e.FullName.EndsWith('/'))
            .Select(e => (Entry: e, Relative: e.FullName[root.Length..]))
            .ToList();
        if (files.Any(f => IsUnsafeArchivePath(f.Relative)))
        {
            Add(app.Name, SetupStatus.Fail, "The download contains an unsafe path.");
            return AppInstall.Failed;
        }

        string newParam;
        using (var reader = new StreamReader(param.Open()))
        {
            newParam = await reader.ReadToEndAsync(cancellationToken);
        }

        var archiveTitleId = ReadTitleId(newParam);
        if (!string.Equals(archiveTitleId, app.TitleId, StringComparison.Ordinal))
        {
            Add(app.Name, SetupStatus.Fail, $"The download's param.json names title '{archiveTitleId ?? "(none)"}', expected {app.TitleId}. Nothing was installed.");
            return AppInstall.Failed;
        }

        var remote = $"{HomebrewRoot}/{app.TitleId}";
        var existingParam = await services.Files.ReadTextAsync(remote + "/" + ParamSuffix, MaxTextBytes, cancellationToken);
        if (existingParam is not null && !options.Force)
        {
            if (existingParam.Trim() == newParam.Trim())
            {
                Add(app.Name, SetupStatus.Ok, $"{app.Version} is already installed in {remote}.");
                return AppInstall.Unchanged;
            }

            // A cluster may still be on the previous pin. Replacing it here would change every console that
            // setup is rerun against. update --apps is the explicit upgrade, and it will not downgrade.
            if (!options.ReplaceDifferentApp)
            {
                Add(app.Name, SetupStatus.Warn, KeptAppMessage(existingParam, app.Version));
                return AppInstall.Unchanged;
            }
        }

        var inPlace = existingParam is not null || await services.Files.DirectoryExistsAsync(remote, cancellationToken);
        var destination = inPlace ? remote : $"{StagingRoot}/{app.TitleId}";
        Ui.Info(inPlace
            ? $"Updating {app.Name} {app.Version} in place ({files.Count} files)"
            : $"Installing {app.Name} {app.Version} ({files.Count} files) through a staging folder");

        // Only log lines written after this point can belong to this install.
        _installLogBaseline = ShadowMountLog.CountInstalled(await services.Files.ReadTextAsync(ShadowMountLogPath, MaxTextBytes, cancellationToken), app.TitleId);

        // Keep the upload and the permission repair on the console that accepted the first connection.
        await using var address = await services.Files.HoldAddressAsync(cancellationToken);

        // param.json goes last so a half-copied folder is not mistaken for a complete title.
        foreach (var (entry, relative) in files.OrderBy(f => f.Relative == ParamSuffix))
        {
            await using var stream = entry.Open();
            var remoteFile = $"{destination}/{relative}";
            await services.Files.UploadAsync(stream, remoteFile, null, cancellationToken);
            // PS5LM#169: some FTP clients reset the executable bit. New files from ftpsrv are 0777; an in-place
            // overwrite keeps a previous 0644, so restore 755 on the two files the title needs to start.
            if (relative is "eboot.bin" or "sce_module/libc.prx"
                && !await services.Files.TrySetPermissionsAsync(remoteFile, "755", cancellationToken))
            {
                Add(app.Name, SetupStatus.Warn, $"Could not set mode 755 on {remoteFile}. The file was copied; check that it is executable.");
            }
        }

        if (!inPlace)
        {
            await services.Files.MoveDirectoryAsync(destination, remote, cancellationToken);
        }

        Add(app.Name, SetupStatus.Ok, $"Installed {app.Version} to {remote}.");
        return AppInstall.Copied;
    }

    internal static string? ReadTitleId(string paramJson)
    {
        try
        {
            using var document = JsonDocument.Parse(paramJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var name in new[] { "titleId", "title_id" })
            {
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string KeptAppMessage(string existingParam, string pinnedTag)
    {
        if (!AppVersion.TryParseParam(existingParam, out var running))
        {
            return $"Installed build differs from {pinnedTag}. Left in place; run update --apps to upgrade.";
        }

        var installed = AppVersion.Format(running);
        if (AppVersion.TryParseTag(pinnedTag, out var pinned) && running.CompareTo(pinned) > 0)
        {
            return $"Installed {installed} is newer than pinned {pinnedTag}. Left in place. Run update --apps --force to replace it.";
        }

        return $"Installed {installed}, pinned {pinnedTag}. Left in place; run update --apps to upgrade.";
    }

    internal enum ShadowMountWait
    {
        Registered,
        TimedOut,
        NotRunning,
    }

    // Step 9: ShadowMountPlus scans on a timer; nothing can force it, so wait and look.
    internal async Task<ShadowMountWait> WaitForShadowMountAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        var shadow = manifest.Payloads.FirstOrDefault(payload => payload.Id.Equals("shadowmountplus", StringComparison.OrdinalIgnoreCase));
        if (shadow is not null)
        {
            var processes = await services.Manager.GetProcessesAsync(cancellationToken);
            if (processes is not null && !await IsReadyAsync(shadow, cancellationToken, processes))
            {
                var why = _notes.GetValueOrDefault(shadow.Id);
                var detail = $"ShadowMountPlus is not running, so {app.TitleId} cannot be registered yet.";
                if (!string.IsNullOrWhiteSpace(why))
                {
                    detail += " " + why;
                }

                Ui.Info(detail);
                Add("ShadowMountPlus install", SetupStatus.Warn, detail);
                return ShadowMountWait.NotRunning;
            }
        }

        Ui.Info($"Waiting for ShadowMountPlus to register {app.TitleId}");
        var seen = await WaitForAsync(ct => TitleKnownAsync(app.TitleId, ct), options.Wait(options.AppInstallTimeout), cancellationToken);
        Add(
            "ShadowMountPlus install",
            seen ? SetupStatus.Ok : SetupStatus.Warn,
            seen
                ? $"{app.Name} ({app.TitleId}) is registered on the console."
                : $"{app.TitleId} did not show up within {options.AppInstallTimeout.TotalMinutes:0} minutes. ShadowMountPlus pauses scanning while a game is in the foreground; check /data/shadowmount/debug.log.");
        return seen ? ShadowMountWait.Registered : ShadowMountWait.TimedOut;
    }

    // VoidShell only rescans on its own timer and on request; ask it, then confirm it lists the title.
    private async Task<bool> RequestVoidShellRescanAsync(CancellationToken cancellationToken) =>
        manifest.Payloads.Any(p => p.Id == "voidshell")
        && await services.Probe.PortOpenAsync(options.VoidShellPort, cancellationToken)
        && await services.Probe.PostAsync(options.VoidShellPort, "/api/rescan", cancellationToken);

    internal async Task RefreshVoidShellLibraryAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        if (!await RequestVoidShellRescanAsync(cancellationToken))
        {
            return;
        }

        Ui.Info("Asked VoidShell to rescan its library");
        var listed = await WaitForAsync(ct => ListedByVoidShellAsync(app.TitleId, ct), options.Wait(TimeSpan.FromSeconds(30)), cancellationToken);
        Add(
            "VoidShell library",
            listed ? SetupStatus.Ok : SetupStatus.Warn,
            listed
                ? $"{app.Name} ({app.TitleId}) was registered: it is listed in the VoidShell library after a library rescan."
                : $"VoidShell was asked to rescan but does not list {app.TitleId} yet. It rescans on its own every few seconds; reload the dashboard.");
    }

    // Step 9: everything reachable now?
    private async Task FinalCheckAsync(CancellationToken cancellationToken)
    {
        var version = await services.Manager.GetVersionAsync(cancellationToken);
        Add(
            "Payload Manager",
            version is null ? SetupStatus.Fail : SetupStatus.Ok,
            version is null ? $"Not answering on port {options.PayloadManagerPort}." : $"Version {version} answers on port {options.PayloadManagerPort}.");

        var processes = await services.Manager.GetProcessesAsync(cancellationToken);
        foreach (var payload in manifest.Payloads)
        {
            var ready = await IsReadyAsync(payload, cancellationToken, processes);
            var how = payload.Ready.Port > 0 ? $"port {PortFor(payload)}" : $"process {string.Join(" or ", payload.Ready.Processes!)}";
            var failure = payload.Optional ? SetupStatus.Warn : SetupStatus.Fail;
            var detail = $"Not running ({how}). {_notes.GetValueOrDefault(payload.Id)}".TrimEnd();
            if (!ready && payload.Optional && !string.IsNullOrWhiteSpace(payload.OptionalNote))
            {
                detail += $" Optional: {payload.OptionalNote}";
            }

            Add(payload.Name, ready ? SetupStatus.Ok : failure, ready ? $"Running ({how})." : detail);
        }

        var voidShell = manifest.Payloads.FirstOrDefault(p => p.Id == "voidshell");
        if (voidShell is not null && await services.Probe.PortOpenAsync(options.VoidShellPort, cancellationToken))
        {
            var html = await services.Probe.HtmlAsync(options.VoidShellPort, "/", cancellationToken);
            Add(
                "VoidShell dashboard",
                html ? SetupStatus.Ok : SetupStatus.Warn,
                html ? $"http://{options.Host}:{options.VoidShellPort}/ serves the dashboard." : "The port answers, but the dashboard page does not load (index.html missing?).");
        }

        var autoload = await services.Manager.GetAutoloadAsync(cancellationToken);
        if (autoload is { Enabled: false })
        {
            Add("Autoload", SetupStatus.Warn, "Autoload is switched off.");
        }
    }

    private int _installLogBaseline;

    internal enum AppInstall
    {
        Failed,
        Unchanged,
        Copied,
    }

    private async Task<bool> ListedByVoidShellAsync(string titleId, CancellationToken cancellationToken)
    {
        if (services.VoidShell is null)
        {
            return false;
        }

        var snapshot = await services.VoidShell.ProbeAsync(cancellationToken);
        return snapshot.Available && snapshot.InstalledTitleIds.Any(id => id.Equals(titleId, StringComparison.OrdinalIgnoreCase));
    }

    // Nothing was copied, so an old "installed game" log line proves nothing: only the live registration counts.
    private async Task CheckExistingRegistrationAsync(ManifestApp app, CancellationToken cancellationToken)
    {
        // Always ask for a rescan first: a listing from before this run could be stale.
        var rescanned = await RequestVoidShellRescanAsync(cancellationToken);
        if (rescanned)
        {
            Ui.Info("Asked VoidShell to rescan its library");
        }

        var listed = await WaitForAsync(ct => ListedByVoidShellAsync(app.TitleId, ct), options.Wait(TimeSpan.FromSeconds(rescanned ? 30 : 0)), cancellationToken);

        Add(
            "ShadowMountPlus install",
            listed ? SetupStatus.Ok : SetupStatus.Warn,
            listed
                ? $"{app.Name} ({app.TitleId}) is registered on the console{(rescanned ? ": listed in the VoidShell library after a library rescan" : string.Empty)}."
                : $"{app.Name} was already in place and nothing was copied, so setup cannot confirm the registration (VoidShell does not list it). Check the home screen.");
    }

    private async Task<bool> TitleKnownAsync(string titleId, CancellationToken cancellationToken)
    {
        if (await ListedByVoidShellAsync(titleId, cancellationToken))
        {
            return true;
        }

        // VoidShell's library can be empty for titles ShadowMountPlus installed, so read ShadowMountPlus's own
        // "installed game <id>" line, counting only lines written since this run copied the files.
        var log = await services.Files.ReadTextAsync(ShadowMountLogPath, MaxTextBytes, cancellationToken);
        return ShadowMountLog.CountInstalled(log, titleId) > _installLogBaseline;
    }

    internal async Task<bool> IsReadyAsync(ManifestPayload payload, CancellationToken cancellationToken, IReadOnlySet<string>? known = null)
    {
        if (payload.Ready.Port > 0)
        {
            return await services.Probe.PortOpenAsync(PortFor(payload), cancellationToken);
        }

        var processes = known ?? await services.Manager.GetProcessesAsync(cancellationToken);
        return processes is not null && payload.Ready.Processes!.Any(processes.Contains);
    }

    private int PortFor(ManifestPayload payload) => payload.Id.ToLowerInvariant() switch
    {
        "ftpsrv" => options.FtpPort,
        "elfldr" => options.ElfldrPort,
        "voidshell" => options.VoidShellPort,
        _ => payload.Ready.Port,
    };

    // The companion uploads into local/{id} as {id}.elf. A repository entry can share the id and is only a
    // fallback, so a mirror of upstream ftpsrv does not hide the file setup placed or get launched in its place.
    internal static ManagedPayload? FindStored(IReadOnlyList<ManagedPayload> inventory, ManifestPayload payload) =>
        inventory.FirstOrDefault(item => item.Slot.Equals("local/" + payload.Id, StringComparison.Ordinal))
        ?? inventory.FirstOrDefault(item => item.FileName.Equals(payload.UploadName, StringComparison.Ordinal))
        ?? inventory.FirstOrDefault(item => !item.Slot.StartsWith("local/", StringComparison.Ordinal)
            && string.Equals(item.Id, payload.Id, StringComparison.OrdinalIgnoreCase));

    internal async Task<bool> WaitForAsync(Func<CancellationToken, Task<bool>> check, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = services.Time.GetUtcNow() + timeout;
        while (true)
        {
            if (await check(cancellationToken))
            {
                return true;
            }

            if (services.Time.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(options.WaitOverride ?? options.PollInterval, services.Time, cancellationToken);
        }
    }

    internal void Add(string component, SetupStatus status, string message) => _lines.Add(new ReportLine(component, status, message));

    internal string? LaunchNote(string payloadId) => _notes.GetValueOrDefault(payloadId);

    private void Notify(string message) => Ui.Info(message);

    /// <summary>
    /// An archive path that could leave the install folder: a backslash (a separator on the console's tools but not in
    /// a zip), a leading slash, or a <c>.</c> or <c>..</c> segment. A name that merely contains two
    /// dots (<c>a..b.png</c>) is fine.
    /// </summary>
    internal static bool IsUnsafeArchivePath(string relative) =>
        relative.Contains('\\', StringComparison.Ordinal)
        || relative.StartsWith('/')
        || relative.Split('/').Any(segment => segment is ".." or ".");
}
