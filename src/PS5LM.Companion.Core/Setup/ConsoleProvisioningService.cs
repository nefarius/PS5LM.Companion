using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.Core.Setup;

/// <summary>
/// Runs <see cref="SetupRunner"/> and <see cref="UpdateRunner"/> as background jobs for the web interface. A run can
/// take minutes, so it lives here and not in a request or a dialog. Always uses the pinned manifest.
/// A console or host has at most one active job; edits and removal of a console are refused while one runs.
/// </summary>
public sealed class ConsoleProvisioningService : IDisposable
{
    public const int MaxFinishedJobs = 25;
    private const int MaxLogEntries = 2000;

    private readonly IConsoleRegistry _registry;
    private readonly ISetupSessionFactory _sessions;
    private readonly TransferService _transfers;
    private readonly TimeProvider _time;
    private readonly Lazy<SetupManifest> _manifest;
    private readonly Action<ProvisioningLogLevel, string, Exception?>? _log;
    private readonly Lock _gate = new();
    private readonly List<JobState> _jobs = [];
    private readonly HashSet<ConsoleRuntime> _activeConsoles = [];
    private readonly Dictionary<string, int> _activeHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public ConsoleProvisioningService(
        IConsoleRegistry registry,
        ISetupSessionFactory sessions,
        TransferService transfers,
        TimeProvider time,
        SetupManifest? manifest = null,
        Action<ProvisioningLogLevel, string, Exception?>? log = null)
    {
        _registry = registry;
        _sessions = sessions;
        _transfers = transfers;
        _time = time;
        _manifest = new Lazy<SetupManifest>(() => manifest ?? SetupManifest.LoadEmbedded());
        _log = log;
    }

    /// <summary>Replaces every wait and pause of the runners. Tests set a few milliseconds.</summary>
    internal TimeSpan? WaitOverride { get; init; }

    /// <summary>Raised after a job or one of its targets changed. May come from any thread.</summary>
    public event Action? Changed;

    /// <summary>The pinned manifest, or null when it cannot be read.</summary>
    public SetupManifest? Manifest
    {
        get
        {
            try
            {
                return _manifest.Value;
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                return null;
            }
        }
    }

    public IReadOnlyList<ProvisioningJob> All()
    {
        lock (_gate)
        {
            return _jobs.Select(job => job.Snapshot()).OrderByDescending(job => job.StartedAt).ToList();
        }
    }

    public ProvisioningJob? Find(string? jobId)
    {
        lock (_gate)
        {
            return _jobs.FirstOrDefault(job => string.Equals(job.Id, jobId, StringComparison.Ordinal))?.Snapshot();
        }
    }

    public bool HasActive
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Any(job => job.Snapshot().IsActive);
            }
        }
    }

    /// <summary>True while a job works on this console, by id or by its host.</summary>
    public bool HasActiveFor(string consoleId)
    {
        var console = _registry.Find(consoleId);
        lock (_gate)
        {
            return console is not null && (_activeConsoles.Contains(console) || _activeHosts.ContainsKey(console.Host.Trim()));
        }
    }

    /// <summary>
    /// Runs a change of a console (edit, rename, removal) under the same gate that admits jobs, so a job cannot
    /// start between the check and the commit. Returns false without running it while a job owns the console.
    /// </summary>
    public bool TryMutate(string consoleId, Action mutation)
    {
        lock (_gate)
        {
            if (HasActiveFor(consoleId))
            {
                return false;
            }

            mutation();
            return true;
        }
    }

    /// <summary>
    /// Holds a console for a short write of its own (boot settings) so no job is admitted for it meanwhile.
    /// Null while a job or another reservation owns the console. Dispose to release.
    /// </summary>
    public IDisposable? TryReserve(ConsoleRuntime expected)
    {
        lock (_gate)
        {
            var console = _registry.Find(expected.Id);
            if (_disposed || console is null || !ReferenceEquals(console, expected) || HasActiveFor(expected.Id))
            {
                return null;
            }

            var host = console.Host.Trim();
            _activeConsoles.Add(console);
            _activeHosts[host] = _activeHosts.GetValueOrDefault(host) + 1;
            return new Reservation(this, console, host);
        }
    }

    private void Release(ConsoleRuntime console, string host)
    {
        lock (_gate)
        {
            _activeConsoles.Remove(console);
            var left = _activeHosts.GetValueOrDefault(host) - 1;
            if (left <= 0)
            {
                _activeHosts.Remove(host);
            }
            else
            {
                _activeHosts[host] = left;
            }
        }

        Raise();
    }

    private sealed class Reservation(ConsoleProvisioningService owner, ConsoleRuntime console, string host) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(console, host);
            }
        }
    }

    public bool HasActiveForHost(string host)
    {
        lock (_gate)
        {
            return _activeHosts.ContainsKey(host.Trim());
        }
    }

    /// <summary>The id of the running job that works on this console, if any.</summary>
    public string? ActiveJobFor(string consoleId)
    {
        var console = _registry.Find(consoleId);
        if (console is null)
        {
            return null;
        }

        lock (_gate)
        {
            return _jobs.FirstOrDefault(job => job.Active && job.Touches(console))?.Id;
        }
    }

    public bool Cancel(string jobId)
    {
        lock (_gate)
        {
            var job = _jobs.FirstOrDefault(item => item.Id == jobId && item.Active);
            if (job is null)
            {
                return false;
            }

            job.Cancel();
            return true;
        }
    }

    public ProvisioningStartResult StartSetup(ConsoleSetupRequest request)
    {
        var host = (request.Host ?? string.Empty).Trim();
        var options = new PS5Options
        {
            Host = host,
            FtpPort = request.FtpPort,
            ElfldrPort = request.ElfldrPort,
            PayloadManagerUrl = string.IsNullOrWhiteSpace(request.PayloadManagerUrl) ? null : request.PayloadManagerUrl.Trim(),
            VoidShellPort = request.VoidShellPort,
            DisplayName = Trimmed(request.DisplayName),
            Description = Trimmed(request.Description),
            Location = Trimmed(request.Location),
        };
        var errors = ConsoleSettings.Errors("ok", options);
        if (errors.Count > 0)
        {
            return Invalid(string.Join(" ", errors));
        }

        if (SplitDevice(options) is { } split)
        {
            return Invalid(split);
        }

        var manifest = Manifest;
        if (manifest is null)
        {
            return Invalid("The pinned setup manifest is not available.");
        }

        string? appId = null;
        if (!request.SkipApp)
        {
            appId = manifest.Apps.FirstOrDefault(app => app.Id.Equals(request.AppId, StringComparison.OrdinalIgnoreCase))?.Id;
            if (appId is null)
            {
                return Invalid($"Choose an app ({string.Join(" or ", manifest.Apps.Select(app => app.Id))}), or skip the app.");
            }
        }

        string? consoleId = null;
        if (request.RegisterConsole)
        {
            consoleId = (Trimmed(request.ConsoleId) ?? ConsoleIds.Suggest(request.DisplayName)).ToLowerInvariant();
            if (!ConsoleIds.IsValid(consoleId))
            {
                return Invalid("The console id must be 1-40 lowercase letters, digits or hyphens, and not start or end with a hyphen.");
            }

            if (_registry.Find(consoleId) is not null)
            {
                return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"A console with the id '{consoleId}' already exists.");
            }

            if (_registry.All.Any(console => string.Equals(console.Host.Trim(), host, StringComparison.OrdinalIgnoreCase)))
            {
                return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"A console with the host '{host}' is already managed. Use update instead.");
            }
        }

        // A console that is already managed may have work in progress; a fresh target has none to check.
        var managed = _registry.All.FirstOrDefault(console =>
            string.Equals(console.Host.Trim(), host, StringComparison.OrdinalIgnoreCase)
            && BootSettings.IsBusy(console.Store.Current, _transfers.HasActive(console.Id)));
        if (managed is not null)
        {
            return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"{managed.Name} has a transfer or model load running. Wait for it to finish before setting it up again.");
        }

        var job = new JobState(ProvisioningKind.Setup, $"Set up {host}", _time, [new ProvisioningTargetResult(host, host, consoleId)]);
        lock (_gate)
        {
            if (_disposed)
            {
                return Invalid("The companion is shutting down.");
            }

            if (_activeHosts.ContainsKey(host))
            {
                return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"A job is already running for {host}.");
            }

            Register(job, [], [host]);
        }

        job.Run(_shutdown.Token, token => RunSetupAsync(job, request, options, appId, consoleId, manifest, token), Finished, (ex, message) => Log(ProvisioningLogLevel.Error, $"Provisioning job {job.Id} ({job.Title}) stopped unexpectedly: {message}", ex));
        Log(ProvisioningLogLevel.Information, $"Provisioning job {job.Id} ({job.Kind}) started: {job.Title}.");
        Raise();
        return new ProvisioningStartResult(ProvisioningStartStatus.Started, null, job.Id);
    }

    public ProvisioningStartResult StartUpdate(string consoleId, ConsoleUpdateRequest request)
    {
        var console = _registry.Find(consoleId);
        if (console is null)
        {
            return new ProvisioningStartResult(ProvisioningStartStatus.NotFound, $"The console '{consoleId}' is not configured.");
        }

        return StartUpdateCore([console], request, ProvisioningKind.Update, $"Update {console.Name}");
    }

    public ProvisioningStartResult StartFleetUpdate(FleetUpdateRequest request)
    {
        if (request.ConsoleIds.Count == 0)
        {
            return Invalid("Choose the consoles to update.");
        }

        var consoles = new List<ConsoleRuntime>();
        foreach (var id in request.ConsoleIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_registry.Find(id) is not { } console)
            {
                return new ProvisioningStartResult(ProvisioningStartStatus.NotFound, $"The console '{id}' is not configured.");
            }

            consoles.Add(console);
        }

        return StartUpdateCore(consoles, request.Options, ProvisioningKind.FleetUpdate, $"Update {consoles.Count} consoles");
    }

    private ProvisioningStartResult StartUpdateCore(IReadOnlyList<ConsoleRuntime> consoles, ConsoleUpdateRequest request, ProvisioningKind kind, string title)
    {
        var manifest = Manifest;
        if (manifest is null)
        {
            return Invalid("The pinned setup manifest is not available.");
        }

        string? appId = null;
        if (!string.IsNullOrWhiteSpace(request.AppId))
        {
            appId = manifest.Apps.FirstOrDefault(app => app.Id.Equals(request.AppId, StringComparison.OrdinalIgnoreCase))?.Id;
            if (appId is null)
            {
                return Invalid($"Unknown app '{request.AppId}'. Choose {string.Join(" or ", manifest.Apps.Select(app => app.Id))}.");
            }

            if (!request.IncludeApps)
            {
                return Invalid("An app can only be chosen together with updating apps.");
            }
        }

        if (request.RestartApps && !request.IncludeApps)
        {
            return Invalid("Closing and relaunching the app can only be chosen together with updating apps.");
        }

        if (kind == ProvisioningKind.Update && !request.CheckOnly && BootSettings.IsBusy(consoles[0].Store.Current, _transfers.HasActive(consoles[0].Id)))
        {
            return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, "A transfer or model load is running. Wait for it to finish before updating.");
        }

        foreach (var console in consoles)
        {
            if (SplitDevice(console.Options) is { } split)
            {
                return Invalid($"{console.Name}: {split}");
            }
        }

        var job = new JobState(kind, title, _time, consoles.Select(console => new ProvisioningTargetResult(console.Name, console.Host, console.Id)).ToList());
        lock (_gate)
        {
            if (_disposed)
            {
                return Invalid("The companion is shutting down.");
            }

            foreach (var console in consoles)
            {
                // An edit or removal may have replaced the runtime since it was looked up.
                if (!ReferenceEquals(_registry.Find(console.Id), console))
                {
                    return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"The console '{console.Name}' changed while the update started. Try again.");
                }

                if (_activeConsoles.Contains(console) || _activeHosts.ContainsKey(console.Host.Trim()))
                {
                    return new ProvisioningStartResult(ProvisioningStartStatus.Conflict, $"A job is already running for {console.Name}.");
                }
            }

            Register(job, consoles, consoles.Select(console => console.Host.Trim()));
        }

        job.Run(_shutdown.Token, token => RunUpdatesAsync(job, consoles, request, appId, manifest, token), Finished, (ex, message) => Log(ProvisioningLogLevel.Error, $"Provisioning job {job.Id} ({job.Title}) stopped unexpectedly: {message}", ex));
        Log(ProvisioningLogLevel.Information, $"Provisioning job {job.Id} ({job.Kind}) started: {job.Title}.");
        Raise();
        return new ProvisioningStartResult(ProvisioningStartStatus.Started, null, job.Id);
    }

    /// <summary>
    /// The runners check FTP on the host and act through Payload Manager. A Payload Manager address on another
    /// host would split one run across two devices, so the web jobs refuse it.
    /// </summary>
    private static string? SplitDevice(PS5Options options)
    {
        if (string.IsNullOrWhiteSpace(options.PayloadManagerUrl))
        {
            return null;
        }

        return Uri.TryCreate(options.PayloadManagerUrl.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, options.Host.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : "The Payload Manager address points at a different host than the console. Use the CLI for that setup, or clear the address.";
    }

    private void Register(JobState job, IEnumerable<ConsoleRuntime> consoles, IEnumerable<string> hosts)
    {
        job.Consoles = consoles.ToList();
        job.Hosts = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var console in job.Consoles)
        {
            _activeConsoles.Add(console);
        }

        foreach (var host in job.Hosts)
        {
            _activeHosts[host] = _activeHosts.GetValueOrDefault(host) + 1;
        }

        _jobs.Add(job);
    }

    private void Finished(JobState job, ProvisioningState outcome)
    {
        Log(
            outcome == ProvisioningState.Failed ? ProvisioningLogLevel.Warning : ProvisioningLogLevel.Information,
            $"Provisioning job {job.Id} ({job.Kind}) finished with state {outcome}: {job.Title}.");

        lock (_gate)
        {
            job.Complete(outcome);
            foreach (var console in job.Consoles)
            {
                _activeConsoles.Remove(console);
            }

            foreach (var host in job.Hosts)
            {
                var left = _activeHosts.GetValueOrDefault(host) - 1;
                if (left <= 0)
                {
                    _activeHosts.Remove(host);
                }
                else
                {
                    _activeHosts[host] = left;
                }
            }

            var finished = _jobs.Where(item => !item.Active).OrderBy(item => item.FinishedAt).ToList();
            foreach (var old in finished.Take(Math.Max(0, finished.Count - MaxFinishedJobs)))
            {
                _jobs.Remove(old);
            }
        }

        Raise();
    }

    private async Task RunSetupAsync(
        JobState job,
        ConsoleSetupRequest request,
        PS5Options options,
        string? appId,
        string? consoleId,
        SetupManifest manifest,
        CancellationToken cancellationToken)
    {
        job.UpdateTarget(0, target => target with { State = ProvisioningTargetState.Running });
        Raise();
        try
        {
            var setup = new SetupOptions(options.Host, appId)
            {
                UpgradePayloadManager = request.UpgradePayloadManager,
                Force = request.Force,
                SkipApp = request.SkipApp,
                FtpPort = options.FtpPort,
                ElfldrPort = options.ElfldrPort,
                PayloadManagerPort = options.PayloadManagerBaseAddress().Port,
                VoidShellPort = options.VoidShellPort,
                WaitOverride = WaitOverride,
            };
            using var session = _sessions.Create(options, new JobSetupUi(job, Raise));
            var report = await new SetupRunner(manifest, setup, session.Services).RunAsync(cancellationToken);
            LogReportIssues(job.Id, options.Host, report.Lines);

            string? registered = null;
            string? registrationError = null;
            if (consoleId is not null && report.ExitCode == 0)
            {
                try
                {
                    var result = _registry.Add(consoleId, options);
                    if (result.Succeeded)
                    {
                        registered = result.Console?.Id ?? consoleId;
                    }
                    else
                    {
                        registrationError = result.Message ?? "The console could not be added.";
                        Log(ProvisioningLogLevel.Warning, $"Provisioning job {job.Id} could not register console '{consoleId}' ({options.Host}): {registrationError}");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    registrationError = "The console could not be saved. Check the companion's data folder permissions.";
                    Log(ProvisioningLogLevel.Error, $"Provisioning job {job.Id} failed to save registered console '{consoleId}' ({options.Host}).", ex);
                }
            }

            job.UpdateTarget(0, target => target with
            {
                State = ProvisioningTargetState.Done,
                Lines = report.Lines,
                ExitCode = report.ExitCode,
                RegisteredConsoleId = registered,
                RegistrationError = registrationError,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            job.UpdateTarget(0, target => target with { State = ProvisioningTargetState.Skipped, Message = "Cancelled." });
            throw;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Log(ProvisioningLogLevel.Error, $"Provisioning job {job.Id} setup failed on {options.Host}: {Describe(ex)}", ex);
            job.UpdateTarget(0, target => target with { State = ProvisioningTargetState.Done, ExitCode = 2, Message = Describe(ex) });
        }
    }

    private async Task RunUpdatesAsync(
        JobState job,
        IReadOnlyList<ConsoleRuntime> consoles,
        ConsoleUpdateRequest request,
        string? appId,
        SetupManifest manifest,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < consoles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var console = consoles[index];
            var slot = index;
            if (!request.CheckOnly && BootSettings.IsBusy(console.Store.Current, _transfers.HasActive(console.Id)))
            {
                job.UpdateTarget(slot, target => target with
                {
                    State = ProvisioningTargetState.Skipped,
                    Message = "A transfer or model load is running, so this console was skipped.",
                });
                Raise();
                continue;
            }

            job.UpdateTarget(slot, target => target with { State = ProvisioningTargetState.Running });
            job.Prefix = consoles.Count > 1 ? console.Name : null;
            Raise();
            try
            {
                var options = console.Options;
                var update = new UpdateOptions(options.Host, appId)
                {
                    IncludeApps = request.IncludeApps,
                    IncludeSettings = request.IncludeSettings,
                    CheckOnly = request.CheckOnly,
                    Restart = request.Restart,
                    Force = request.Force,
                    RestartApps = request.RestartApps,
                    UpgradePayloadManager = request.UpgradePayloadManager,
                    FtpPort = options.FtpPort,
                    ElfldrPort = options.ElfldrPort,
                    PayloadManagerPort = options.PayloadManagerBaseAddress().Port,
                    VoidShellPort = options.VoidShellPort,
                    WaitOverride = WaitOverride,
                };
                using var session = _sessions.Create(options, new JobSetupUi(job, Raise));
                var report = await new UpdateRunner(manifest, update, session.Services).RunAsync(cancellationToken);
                LogReportIssues(job.Id, $"{console.Name} ({console.Host})", report.Lines);
                job.UpdateTarget(slot, target => target with
                {
                    State = ProvisioningTargetState.Done,
                    Lines = report.Lines,
                    ExitCode = report.ExitCode,
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                job.UpdateTarget(slot, target => target with { State = ProvisioningTargetState.Skipped, Message = "Cancelled." });
                throw;
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                Log(ProvisioningLogLevel.Error, $"Provisioning job {job.Id} update failed on {console.Name} ({console.Host}): {Describe(ex)}", ex);
                job.UpdateTarget(slot, target => target with { State = ProvisioningTargetState.Done, ExitCode = 2, Message = Describe(ex) });
            }

            await RefreshAsync(console, request, cancellationToken);
            Raise();
        }

        job.Prefix = null;
    }

    /// <summary>Compares the console again so the dashboard flags clear at once. A failure here never fails the job.</summary>
    private async Task RefreshAsync(ConsoleRuntime console, ConsoleUpdateRequest request, CancellationToken cancellationToken)
    {
        if (request.CheckOnly || console.Updates is null || !ReferenceEquals(_registry.Find(console.Id), console))
        {
            return;
        }

        try
        {
            var status = await console.Updates.CheckAsync(cancellationToken);
            if (status.Failure is { Length: > 0 } failure)
            {
                Log(ProvisioningLogLevel.Warning, $"Post-update check on {console.Name} ({console.Host}) reported a failure: {failure}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log(ProvisioningLogLevel.Warning, $"Post-update check on {console.Name} ({console.Host}) failed.", ex);
        }
    }

    private void LogReportIssues(string jobId, string target, IReadOnlyList<ReportLine> lines)
    {
        foreach (var line in lines)
        {
            if (line.Status == SetupStatus.Fail)
            {
                Log(ProvisioningLogLevel.Error, $"Provisioning job {jobId} on {target} failed [{line.Component}]: {line.Message}");
            }
            else if (line.Status == SetupStatus.Warn)
            {
                Log(ProvisioningLogLevel.Warning, $"Provisioning job {jobId} on {target} warning [{line.Component}]: {line.Message}");
            }
        }
    }

    private void Log(ProvisioningLogLevel level, string message, Exception? exception = null)
    {
        if (_log is null)
        {
            return;
        }

        try
        {
            _log(level, message, exception);
        }
        catch
        {
            // Diagnostics must not affect job lifecycle, reservations, or API responses.
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or HttpRequestException or InvalidDataException or InvalidOperationException
            or ArgumentException or TaskCanceledException or Core.Abstractions.ConsoleUnreachableException;

    private static string Describe(Exception ex) =>
        ex is TaskCanceledException ? "A request to the console timed out." : ex.Message;

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ProvisioningStartResult Invalid(string message) => new(ProvisioningStartStatus.Invalid, message);

    private void Raise()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A broken subscriber must not stop a job.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var job in _jobs)
            {
                job.Cancel();
            }
        }

        _shutdown.Cancel();
    }

    private sealed class JobState
    {
        private readonly Lock _lock = new();
        private readonly TimeProvider _time;
        private readonly List<ProvisioningLogEntry> _log = [];
        private readonly ProvisioningTargetResult[] _targets;
        private readonly CancellationTokenSource _cts = new();
        private ProvisioningState _state = ProvisioningState.Running;
        private DateTimeOffset? _finishedAt;

        public JobState(ProvisioningKind kind, string title, TimeProvider time, IReadOnlyList<ProvisioningTargetResult> targets)
        {
            Kind = kind;
            Title = title;
            _time = time;
            _targets = [.. targets];
            StartedAt = time.GetUtcNow();
        }

        public string Id { get; } = Guid.NewGuid().ToString("N")[..12];

        public ProvisioningKind Kind { get; }

        public string Title { get; }

        public DateTimeOffset StartedAt { get; }

        public IReadOnlyList<ConsoleRuntime> Consoles { get; set; } = [];

        public IReadOnlyList<string> Hosts { get; set; } = [];

        /// <summary>Console name put in front of log lines during a fleet run.</summary>
        public string? Prefix { get; set; }

        public bool Active
        {
            get
            {
                lock (_lock)
                {
                    return _state == ProvisioningState.Running;
                }
            }
        }

        public DateTimeOffset? FinishedAt
        {
            get
            {
                lock (_lock)
                {
                    return _finishedAt;
                }
            }
        }

        public bool Touches(ConsoleRuntime console) =>
            Consoles.Contains(console) || Hosts.Contains(console.Host.Trim(), StringComparer.OrdinalIgnoreCase);

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The job already ended.
            }
        }

        public void Append(string message)
        {
            lock (_lock)
            {
                if (_log.Count >= MaxLogEntries)
                {
                    _log.RemoveAt(0);
                }

                _log.Add(new ProvisioningLogEntry(_time.GetUtcNow(), Prefix is null ? message : $"[{Prefix}] {message}"));
            }
        }

        /// <summary>Publishes the terminal state. The service calls it under its gate, together with releasing the reservations.</summary>
        public void Complete(ProvisioningState outcome)
        {
            lock (_lock)
            {
                _state = outcome;
                _finishedAt = _time.GetUtcNow();
            }
        }

        public void UpdateTarget(int index, Func<ProvisioningTargetResult, ProvisioningTargetResult> update)
        {
            lock (_lock)
            {
                _targets[index] = update(_targets[index]);
            }
        }

        public void Run(CancellationToken shutdown, Func<CancellationToken, Task> body, Action<JobState, ProvisioningState> finished, Action<Exception, string> onUnexpectedError)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, shutdown);
            _ = Task.Run(async () =>
            {
                var outcome = ProvisioningState.Succeeded;
                try
                {
                    await body(linked.Token);
                    lock (_lock)
                    {
                        if (_targets.Any(target => target.ExitCode == 2 || target.RegistrationError is not null))
                        {
                            outcome = ProvisioningState.Failed;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    outcome = ProvisioningState.Cancelled;
                }
                catch (Exception ex)
                {
                    outcome = ProvisioningState.Failed;
                    Append("The job stopped: " + ex.Message);
                    onUnexpectedError(ex, ex.Message);
                }
                finally
                {
                    linked.Dispose();
                    finished(this, outcome);
                }
            }, CancellationToken.None);
        }

        public ProvisioningJob Snapshot()
        {
            lock (_lock)
            {
                return new ProvisioningJob(Id, Kind, Title, _state, StartedAt, _finishedAt, [.. _log], [.. _targets]);
            }
        }
    }

    private sealed class JobSetupUi(JobState job, Action changed) : ISetupUi
    {
        public bool CanPrompt => false;

        public void Info(string message)
        {
            job.Append(message);
            changed();
        }

        public bool Confirm(string question) => false;
    }
}
