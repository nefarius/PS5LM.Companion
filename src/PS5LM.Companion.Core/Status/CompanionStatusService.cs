using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Telemetry;
using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Combines FTP discovery, the llama-server probe and ps5-exporter into one <see cref="CompanionStatus"/>.
/// Each source degrades on its own: the companion stays useful before port 8081 exists.
/// </summary>
public sealed class CompanionStatusService(
    PS5Options options,
    IPS5FileSystem fileSystem,
    ILlamaServerProbe llama,
    IConsoleSensorProbe sensorProbe,
    IPayloadCatalog payloads,
    IElfldrProbe elfldr,
    LoadTracker loadTracker,
    TimeProvider time,
    IReadOnlyList<IAppControlProvider>? appControl = null,
    SetupManifest? manifest = null,
    ComponentUpdateService? updates = null)
{
    private readonly TelemetryCalculator _telemetry = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Installation? _installation;
    // UtcTicks of the last lookup; 0 means none. A long is written atomically, a DateTimeOffset is not.
    private long _installationAtTicks;
    private FtpView? _lastFtp;
    private bool? _elfldrListening;
    private long _elfldrAtTicks;
    private int _cacheGeneration;

    /// <summary>
    /// FTP is the slowest source, and ftpsrv crawls while the app loads a model. The status is published with the
    /// last known FTP view after this long, so the lifecycle reflects llama-server and the sensors in time.
    /// </summary>
    private static readonly TimeSpan FtpBudget = TimeSpan.FromSeconds(6);

    /// <summary>The installation found by the last successful lookup, for services that act on the console.</summary>
    public Installation? LastInstallation => _installation;

    /// <summary>Forgets the cached installation, e.g. after the user changed the console settings.</summary>
    public void InvalidateInstallation()
    {
        Interlocked.Increment(ref _cacheGeneration);
        Volatile.Write(ref _installationAtTicks, 0);
        Volatile.Write(ref _elfldrAtTicks, 0);
        if (appControl is not { Count: > 0 })
        {
            return;
        }

        foreach (var provider in appControl)
        {
            provider.InvalidateCache();
        }
    }

    /// <summary>
    /// Refreshes the status. Calls are serialized, because the monitor, transfers, model control and payload
    /// launches all refresh, and the telemetry calculator and installation cache are not thread-safe.
    /// </summary>
    public async Task<CompanionStatus> RefreshAsync(CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            return await RefreshCoreAsync(cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<CompanionStatus> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();

        var llamaTask = llama.ProbeAsync(cancellationToken);
        var sensorTask = sensorProbe.ReadAsync(cancellationToken);
        var catalogTask = payloads.ReadAsync(cancellationToken);
        var elfldrTask = ReadElfldrAsync(now, cancellationToken);
        var appTask = ReadAppControlAsync(cancellationToken);
        Task[] probes = [llamaTask, sensorTask, catalogTask, elfldrTask, appTask];
        FtpView ftp;
        try
        {
            ftp = await ReadFtpWithinBudgetAsync(now, cancellationToken);
        }
        catch
        {
            // Do not leave the parallel probes running unobserved: wait for them and drop their outcome.
            await ObserveAsync(probes);
            throw;
        }

        var probe = await llamaTask;
        var sensors = await sensorTask;
        var catalog = await catalogTask;
        var elfldrListening = await elfldrTask;
        var appSnapshots = await appTask;
        var apps = appSnapshots is null
            ? AppControlStatus.NotChecked with { Message = "The fixed VoidShell fork is not configured for this console." }
            : AppControlEvaluator.Evaluate(appSnapshots, probe.State);
        var (voidShellAnswering, voidShellDetail) = VoidShellDependency(appSnapshots);

        var telemetry = probe.State == LlamaServerState.Serving ? _telemetry.Update(probe.MetricsText, probe.MetricsObservedAt ?? now) : ResetTelemetry();
        if (probe.State == LlamaServerState.Serving)
        {
            loadTracker.ObserveServing(probe.LoadedModel, ftp.CommandPending);
        }
        else
        {
            loadTracker.ObserveNotServing();
        }

        var loadGrace = TimeSpan.FromSeconds(options.LoadGraceSeconds);
        var loadRequested = loadTracker.IsLoading(loadGrace);

        // A slow FTP read only counts as "still there" while a load is under way: the console is busy loading then.
        var lifecycle = DetermineLifecycle(probe, telemetry, ftp.Reachable || (ftp.Stale && loadRequested), loadRequested);
        var loadingModel = lifecycle == CompanionLifecycle.Disconnected ? null : loadTracker.ActiveModel(loadGrace);

        var capabilities = new ConsoleCapabilities(
            Ftp: ftp.Reachable,
            ModelControl: ftp.Installation?.StateRoot is not null,
            ModelUpload: ftp.Installation?.StateRoot is { Writable: true },
            SettingsRead: ftp.SettingsPresent,
            Telemetry: telemetry is not null,
            Sensors: sensors is not null);

        return new CompanionStatus(
            lifecycle,
            ftp.Installation?.Profile?.Variant ?? PS5Variant.Unknown,
            ftp.Installation?.StateRoot?.FtpPath,
            ftp.CommandPending,
            probe.LoadedModel,
            capabilities,
            telemetry,
            sensors,
            Message(lifecycle, ftp),
            now,
            catalog.Available,
            catalog.Available ? null : catalog.Message,
            PayloadDependencies.Evaluate(catalog, ftp.Reachable, sensors is not null, elfldrListening, options.ElfldrPort, voidShellAnswering, voidShellDetail),
            apps,
            appSnapshots?.FirstOrDefault(snapshot => snapshot is { Available: true, Kind: AppProviderKind.VoidShell, Firmware: { Length: > 0 } })?.Firmware,
            FormatInstalledVersion(ftp.Installation),
            MergeUpdates(catalog.ManagerVersion, VoidShellSemVer(appSnapshots)),
            catalog.ManagerVersion,
            loadingModel) { LlamaPeerAddress = probe.PeerAddress };
    }

    private static async Task ObserveAsync(Task[] tasks)
    {
        foreach (var task in tasks)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
                // The caller is already failing with the first error; these are only observed.
            }
        }
    }

    /// <summary>
    /// PS5LM Plus left <c>contentVersion</c> at the package default <c>01.000.000</c> through v0.8.1.
    /// That decodes to 0.0.0 and is not a release. A later Plus build and every PS5LM build keep the
    /// version from <c>param.json</c>. No other installed-version source is already available.
    /// </summary>
    private static string? FormatInstalledVersion(Installation? installation)
    {
        if (installation?.AppVersion is not { } version)
        {
            return null;
        }

        if (installation.Profile?.Variant == PS5Variant.PS5LMPlus
            && version.Major == 0
            && version.Minor == 0
            && version.Patch == 0)
        {
            return null;
        }

        return AppVersion.Format(version);
    }

    private ComponentUpdateStatus MergeUpdates(string? managerVersion, string? voidShellSemVer)
    {
        var live = ComponentUpdates.Live(manifest, managerVersion, voidShellSemVer);
        updates?.NoteLive(live, managerVersion, voidShellSemVer);
        return ComponentUpdates.Merge(
            live,
            updates?.Snapshot ?? ComponentUpdateSnapshot.Empty,
            PayloadManagerVersion.TryParse(managerVersion, out _));
    }

    private static string? VoidShellSemVer(AppProviderSnapshot[]? snapshots) =>
        snapshots?.FirstOrDefault(snapshot => snapshot is { Available: true, Kind: AppProviderKind.VoidShell })?.SemVer;

    private static (bool? Answering, string? Detail) VoidShellDependency(AppProviderSnapshot[]? snapshots)
    {
        if (snapshots is null)
        {
            return (false, "The fixed VoidShell fork is not configured for this console.");
        }

        var snapshot = snapshots.FirstOrDefault(item => item.Kind == AppProviderKind.VoidShell);
        if (snapshot is null)
        {
            return (false, "The fixed VoidShell fork is not configured for this console.");
        }

        if (!snapshot.Available)
        {
            return (false, snapshot.Message ?? "The required VoidShell fork did not answer.");
        }

        var label = !string.IsNullOrWhiteSpace(snapshot.SemVer)
            ? snapshot.SemVer
            : (string.IsNullOrWhiteSpace(snapshot.Version) ? null : snapshot.Version);

        return (true, label is null ? "VoidShell is answering." : $"VoidShell is answering ({label}).");
    }

    // Close needs fresh title evidence, not the dashboard's inference from a live llama-server.
    internal async Task<AppRunState> ReadRunningVariantAsync(PS5Variant variant, CancellationToken cancellationToken)
    {
        var snapshots = await ReadAppControlAsync(cancellationToken);
        return AppControlEvaluator.Evaluate(snapshots ?? []).Apps.Single(app => app.Variant == variant).State;
    }

    private async Task<AppProviderSnapshot[]?> ReadAppControlAsync(CancellationToken cancellationToken)
    {
        if (appControl is not { Count: > 0 })
        {
            return null;
        }

        return await Task.WhenAll(appControl.Select(provider => provider.ProbeAsync(cancellationToken)));
    }

    private static CompanionLifecycle DetermineLifecycle(
        LlamaProbeResult probe,
        TelemetrySnapshot? telemetry,
        bool ftpReachable,
        bool loadRequested)
    {
        switch (probe.State)
        {
            case LlamaServerState.Serving:
                return telemetry is { RequestsProcessing: > 0 } ? CompanionLifecycle.Generating : CompanionLifecycle.Ready;
            case LlamaServerState.Loading:
                return CompanionLifecycle.Loading;
        }

        if (!ftpReachable)
        {
            return CompanionLifecycle.Disconnected;
        }

        return loadRequested ? CompanionLifecycle.Loading : CompanionLifecycle.AppAvailableNoModel;
    }

    private static string? Message(CompanionLifecycle lifecycle, FtpView ftp) => lifecycle switch
    {
        CompanionLifecycle.Disconnected => ftp.Failure ?? "The console's FTP service is not reachable.",
        CompanionLifecycle.AppAvailableNoModel => ftp.Installation?.Message
            ?? (ftp.CommandPending
                ? "A command is waiting; the app has not picked it up (is it running?)."
                : "No model is loaded."),
        _ => null,
    };

    private TelemetrySnapshot? ResetTelemetry()
    {
        _telemetry.Reset();
        return null;
    }

    private async Task<FtpView> ReadFtpWithinBudgetAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(FtpBudget);
        try
        {
            return _lastFtp = await ReadFtpAsync(now, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep what was learned earlier, but report FTP as unverified: nothing was read this time.
            const string slow = "The console's FTP service is slow to answer.";
            return _lastFtp is { } last
                ? last with { Reachable = false, Stale = true, Failure = slow }
                : new FtpView(false, null, false, false, slow, Stale: true);
        }
    }

    private async Task<FtpView> ReadFtpAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _cacheGeneration);
        try
        {
            IReadOnlyList<RemoteEntry>? discoveredListing = null;
            var reusedListing = false;
            var cachedAt = Volatile.Read(ref _installationAtTicks);
            if (_installation is null || !CacheFresh(now, cachedAt, options.DiscoveryCacheSeconds))
            {
                var found = await InstallationDetector.DetectWithListingAsync(fileSystem, options.Variant, cancellationToken);
                _installation = found.Installation;
                discoveredListing = found.StateRootListing;
                reusedListing = found.Installation.StateRoot is not null;
                StampCache(ref _installationAtTicks, now, generation);
            }

            var root = _installation.StateRoot;
            if (root is null)
            {
                return new FtpView(true, _installation, false, false, null);
            }

            // load, unload, quit and settings.json share this folder. One listing answers all four.
            // Discovery already listed this folder on a cache miss, so reuse that listing.
            var entries = reusedListing
                ? discoveredListing
                : await fileSystem.TryListAsync(root.FtpPath, cancellationToken);
            var pending = ConsoleCommandGate.HasPending(entries);
            var settings = entries?.Any(entry => !entry.IsDirectory && entry.Name == VariantProfile.SettingsFile) == true;
            return new FtpView(true, _installation, pending, settings, null);
        }
        catch (ConsoleUnreachableException ex)
        {
            // Keep the last successful installation. Stamp the failed attempt so an expired cache does not
            // rerun full discovery on every poll while the console is still unreachable.
            if (_installation is not null)
            {
                StampCache(ref _installationAtTicks, now, generation);
            }

            return new FtpView(false, null, false, false, ex.Message);
        }
    }

    private async Task<bool> ReadElfldrAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _cacheGeneration);
        var cachedAt = Volatile.Read(ref _elfldrAtTicks);
        if (_elfldrListening is { } cached && CacheFresh(now, cachedAt, options.DiscoveryCacheSeconds))
        {
            return cached;
        }

        var listening = await elfldr.IsListeningAsync(cancellationToken);
        _elfldrListening = listening;
        StampCache(ref _elfldrAtTicks, now, generation);
        return listening;
    }

    private static bool CacheFresh(DateTimeOffset now, long cachedAt, int cacheSeconds) =>
        cachedAt != 0 && cacheSeconds > 0 && now.UtcTicks >= cachedAt
        && now.UtcTicks - cachedAt < TimeSpan.FromSeconds(cacheSeconds).Ticks;

    private void StampCache(ref long cachedAt, DateTimeOffset now, int generation)
    {
        if (Volatile.Read(ref _cacheGeneration) == generation)
        {
            Volatile.Write(ref cachedAt, Math.Max(1, now.UtcTicks));
        }
        else
        {
            Volatile.Write(ref cachedAt, 0);
        }
    }

    private sealed record FtpView(bool Reachable, Installation? Installation, bool CommandPending, bool SettingsPresent, string? Failure, bool Stale = false);
}
