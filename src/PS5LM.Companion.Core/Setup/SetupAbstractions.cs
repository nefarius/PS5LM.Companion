using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Setup;

/// <summary>A payload Payload Manager lists. 0.6.x reports a slot; 0.5.x only a file path.</summary>
/// <param name="Slot">Launch identity (0.6.x), or empty on 0.5.x.</param>
/// <param name="Id">Catalog id when Payload Manager reports one.</param>
/// <param name="FileName">The stored file name, for example <c>elfldr.elf</c>.</param>
/// <param name="Path">The stored path when reported.</param>
public sealed record ManagedPayload(string Slot, string? Id, string FileName, string? Path)
{
    /// <summary>What to pass to the load call: the slot when there is one, else the path.</summary>
    public string LaunchTarget => string.IsNullOrEmpty(Slot) ? Path ?? FileName : Slot;
}

/// <summary>The autoload settings Payload Manager keeps.</summary>
/// <param name="DelaySeconds">Countdown before the list runs. 0 when it was not reported or was outside 0 through 3600.</param>
/// <param name="DelayReported">False when <c>AUTOLOAD_DELAY</c> was absent or outside the range Payload Manager stores.</param>
public sealed record AutoloadConfig(bool Enabled, string List, int DelaySeconds = 0, bool DelayReported = false);

/// <summary>
/// One read of Payload Manager's <c>/autoload_status</c>. 0.6.x names <see cref="State"/>;
/// 0.5.x reports only <see cref="RemainingSeconds"/>.
/// </summary>
/// <param name="State"><c>disabled</c>, <c>waiting</c>, <c>countdown</c>, <c>executing</c>, <c>done</c>, <c>aborted</c> or <c>failed</c>. Null when the manager did not send one.</param>
/// <param name="RemainingSeconds">Countdown seconds still to run. Zero when it was missing or not a number.</param>
/// <param name="Current">The list entry being sent, when the manager names one.</param>
public sealed record AutoloadRun(string? State, int RemainingSeconds, string? Current, int Done, int Total)
{
    /// <summary>
    /// False when the body parsed but named an unknown state, or named neither a known state nor a numeric countdown.
    /// A 0.5.x body with only <c>remaining</c> stays understood.
    /// </summary>
    public bool Understood { get; init; } = true;

    /// <summary>
    /// True while the boot list can still send a payload. A 0.5.x body has no state, so only a countdown above zero counts.
    /// An unknown state is not a reason to wait.
    /// </summary>
    public bool InProgress => State is null
        ? RemainingSeconds > 0
        : State.Equals("waiting", StringComparison.OrdinalIgnoreCase)
            || State.Equals("countdown", StringComparison.OrdinalIgnoreCase)
            || State.Equals("executing", StringComparison.OrdinalIgnoreCase);

    /// <summary>Payload Manager 0.6.x <c>state</c> values. Comparison is ordinal and ignores case.</summary>
    public static bool IsKnownState(string? state) =>
        state is not null
        && (state.Equals("disabled", StringComparison.OrdinalIgnoreCase)
            || state.Equals("waiting", StringComparison.OrdinalIgnoreCase)
            || state.Equals("countdown", StringComparison.OrdinalIgnoreCase)
            || state.Equals("executing", StringComparison.OrdinalIgnoreCase)
            || state.Equals("done", StringComparison.OrdinalIgnoreCase)
            || state.Equals("aborted", StringComparison.OrdinalIgnoreCase)
            || state.Equals("failed", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Payload Manager's administration surface, in the forms that 0.5.x and 0.6.x share and the 0.6.x extras.</summary>
public interface IPayloadManagerAdmin
{
    /// <summary>The reported version text, or <see langword="null"/> when nothing answered.</summary>
    Task<string?> GetVersionAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<ManagedPayload>> ListPayloadsAsync(CancellationToken cancellationToken);

    /// <summary>Stores a payload file; the name decides the slot (and, on 0.5.x, the folder).</summary>
    Task UploadAsync(string fileName, Stream content, CancellationToken cancellationToken) =>
        UploadAsync(fileName, content, replace: false, cancellationToken);

    /// <summary>
    /// Stores a payload file; on 0.6.x, <paramref name="replace"/> sends <c>mode=replace</c> to overwrite an
    /// existing slot, whereas <see langword="false"/> keeps the server's default create-only behavior.
    /// </summary>
    Task UploadAsync(string fileName, Stream content, bool replace, CancellationToken cancellationToken);

    Task<PayloadLaunchResult> LoadAsync(string target, CancellationToken cancellationToken);

    /// <summary>Process names from <c>/processes_list</c>, or <see langword="null"/> when it could not be read.</summary>
    Task<IReadOnlySet<string>?> GetProcessesAsync(CancellationToken cancellationToken);

    /// <summary>Process id to name from <c>/processes_list</c>, or <see langword="null"/> when it could not be read.</summary>
    Task<IReadOnlyDictionary<int, string>?> GetProcessIdsAsync(CancellationToken cancellationToken);

    /// <summary>Asks the manager to terminate a process (<c>/process_kill</c>); false when it refused.</summary>
    Task<bool> KillProcessAsync(int pid, CancellationToken cancellationToken);

    Task<AutoloadConfig?> GetAutoloadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The boot autoload's run, or <see langword="null"/> when <c>/autoload_status</c> could not be read.
    /// Callers that do not track it answer null and setup does not wait.
    /// </summary>
    Task<AutoloadRun?> GetAutoloadRunAsync(CancellationToken cancellationToken) => Task.FromResult<AutoloadRun?>(null);

    /// <param name="delaySeconds">Countdown before the list runs, in seconds. Payload Manager stores 0 through 3600.</param>
    Task SetAutoloadAsync(bool enabled, string list, int delaySeconds, CancellationToken cancellationToken);

    /// <summary>Aborts an active startup autoload countdown or sequence (<c>POST /abort</c>) without changing saved autoload settings.</summary>
    Task<bool> AbortAutoloadAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>Asks the running manager to exit.</summary>
    Task ShutdownAsync(CancellationToken cancellationToken);
}

/// <summary>Downloads an artifact and proves its SHA-256 before returning a local file.</summary>
public interface IArtifactStore
{
    /// <summary>Returns the path of a verified local copy; throws <see cref="InvalidDataException"/> on a hash mismatch.</summary>
    Task<string> FetchAsync(string url, string sha256, CancellationToken cancellationToken);
}

/// <summary>Checks services on the one console being set up.</summary>
public interface IConsoleProbe
{
    Task<bool> PortOpenAsync(int port, CancellationToken cancellationToken);

    /// <summary>True when <c>GET http://host:port{path}</c> answers 2xx with an HTML body.</summary>
    Task<bool> HtmlAsync(int port, string path, CancellationToken cancellationToken);

    /// <summary>True when an empty <c>POST http://host:port{path}</c> answers 2xx.</summary>
    Task<bool> PostAsync(int port, string path, CancellationToken cancellationToken);
}

/// <summary>Sends an ELF straight to elfldr.</summary>
public interface IElfldrSender
{
    Task SendAsync(string filePath, CancellationToken cancellationToken);

    /// <summary>
    /// True when elfldr takes a connection and keeps it open. A wedged elfldr still accepts the connection but
    /// closes it at once, so a port check alone is not enough before something irreversible is stopped.
    /// </summary>
    Task<bool> AcceptsAsync(CancellationToken cancellationToken) => Task.FromResult(true);
}

/// <summary>What setup tells and asks the person running it.</summary>
public interface ISetupUi
{
    bool CanPrompt { get; }

    void Info(string message);

    bool Confirm(string question);
}

/// <summary>Everything setup needs to touch one console.</summary>
public sealed record SetupServices(
    IPayloadManagerAdmin Manager,
    IArtifactStore Artifacts,
    IPS5FileSystem Files,
    IConsoleProbe Probe,
    IElfldrSender Elfldr,
    IAppControlProvider? VoidShell,
    ISetupUi Ui,
    TimeProvider Time);
