using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.Core.Domain;

/// <summary>One entry of a remote directory listing.</summary>
public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTimeOffset? Modified);

/// <summary>
/// A directory as reached over FTP (<see cref="FtpPath"/>) and as the app sees it (<see cref="AppPath"/>).
/// The two differ when an app keeps its files in its own storage: FTP reaches it under
/// <c>/mnt/sandbox/&lt;title&gt;_000/download0</c> while the app sees <c>/download0</c>. PS5LM Plus does this
/// whenever <c>/data</c> is closed; PS5LM does it from 0.11.0.
/// </summary>
/// <param name="Since">
/// The app version that first uses this root. Null means every version. An older installed app is not looked for here.
/// </param>
public sealed record StorageRoot(string Name, string FtpPath, string AppPath, bool Writable, SemanticVersion? Since = null)
{
    /// <summary>Maps a path below <see cref="AppPath"/> to the FTP path, or <see langword="null"/> when outside.</summary>
    public string? ToFtpPath(string appPath) => Remap(appPath, AppPath, FtpPath);

    /// <summary>Maps a path below <see cref="FtpPath"/> to the app's view, or <see langword="null"/> when outside.</summary>
    public string? ToAppPath(string ftpPath) => Remap(ftpPath, FtpPath, AppPath);

    private static string? Remap(string path, string from, string to)
    {
        if (path.Equals(from, StringComparison.Ordinal))
        {
            return to;
        }

        var prefix = from.TrimEnd('/') + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? to.TrimEnd('/') + "/" + path[prefix.Length..] : null;
    }
}

/// <summary>A GGUF file on the console.</summary>
/// <param name="FileName">The file name, e.g. <c>Qwen3.5-9B-Q4_K_M.gguf</c>.</param>
/// <param name="FtpPath">Where FTP reaches it.</param>
/// <param name="AppPath">The path to write into the <c>load</c> command file: how the app sees the file.</param>
/// <param name="SizeBytes">Size in bytes.</param>
/// <param name="Location">The storage root's display name (e.g. "Internal storage", "USB 0").</param>
/// <param name="Loaded">Whether llama-server reports this model as the loaded one.</param>
/// <param name="Writable">Whether the storage root accepts deletion. The PS5LM Plus app folder is listed and read-only.</param>
/// <param name="Loading">Whether the companion asked the app to load this model and the load is still in progress.</param>
public sealed record ModelFile(string FileName, string FtpPath, string AppPath, long SizeBytes, string Location, bool Loaded, bool Writable, bool Loading = false)
{
    /// <summary>Vision projector files (<c>mmproj-*.gguf</c>) sit beside a model and are not loadable on their own.</summary>
    public bool IsProjector => FileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the companion can do against the console right now. Features degrade independently.</summary>
public sealed record ConsoleCapabilities(
    bool Ftp,
    bool ModelControl,
    bool ModelUpload,
    bool SettingsRead,
    bool Telemetry,
    bool Sensors)
{
    public static ConsoleCapabilities None { get; } = new(false, false, false, false, false, false);
}

/// <summary>Counters and derived speeds from llama-server's <c>/metrics</c>.</summary>
public sealed record TelemetrySnapshot(
    double TokensGenerated,
    double PromptTokens,
    double RequestsProcessing,
    double GenerationTokensPerSecond,
    double PromptTokensPerSecond,
    DateTimeOffset SampledAt);

/// <summary>Free and total space of a console drive, from ps5-exporter.</summary>
public sealed record DriveSpace(string MountPoint, long TotalBytes, long FreeBytes);

/// <summary>Console sensors from ps5-exporter; <see langword="null"/> where it could not be read.</summary>
public sealed record ConsoleSensors(
    double? SocTemperatureC,
    double? CpuTemperatureC,
    double? SocPowerWatts,
    double? FanDuty,
    IReadOnlyList<DriveSpace> Drives);

/// <summary>One console dependency as the dashboard and REST API present it.</summary>
/// <param name="Id">Stable Payload Manager id, such as <c>etahen</c>.</param>
/// <param name="Name">Text shown to the user.</param>
/// <param name="Requirement">Required, recommended or bundled.</param>
/// <param name="Presence">Installed, missing, bundled, or not known.</param>
/// <param name="Health">Verified, launch recorded, unknown or unavailable.</param>
/// <param name="CanLaunch">Whether a Launch action can be offered for the current slot.</param>
/// <param name="Message">Why the companion reached this conclusion.</param>
public sealed record DependencyStatus(
    string Id,
    string Name,
    DependencyRequirement Requirement,
    DependencyPresence Presence,
    DependencyHealth Health,
    bool CanLaunch,
    string Message);

/// <summary>The normalised state the dashboard and REST API present.</summary>
public sealed record CompanionStatus(
    CompanionLifecycle Lifecycle,
    PS5Variant Variant,
    string? ControlRoot,
    bool CommandPending,
    string? LoadedModel,
    ConsoleCapabilities Capabilities,
    TelemetrySnapshot? Telemetry,
    ConsoleSensors? Sensors,
    string? Message,
    DateTimeOffset UpdatedAt,
    bool PayloadManagerAvailable,
    string? PayloadManagerMessage,
    IReadOnlyList<DependencyStatus> Dependencies,
    AppControlStatus? AppControl = null,
    string? FirmwareVersion = null,
    /// <summary>The installed app version, such as <c>0.11.0</c>, or null when <c>param.json</c> could not be read.</summary>
    string? AppVersion = null,
    ComponentUpdateStatus? Updates = null,
    /// <summary>The text from Payload Manager <c>/version</c>, when it parsed as a version.</summary>
    string? PayloadManagerVersion = null,
    /// <summary>
    /// The model the companion asked the app to load, while that load is still in progress.
    /// Null when no companion-initiated load is pending, including loads started on the console.
    /// </summary>
    string? LoadingModel = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LlamaPeerAddress { get; init; }

    public static CompanionStatus Initial { get; } = new(
        CompanionLifecycle.Disconnected,
        PS5Variant.Unknown,
        null,
        false,
        null,
        ConsoleCapabilities.None,
        null,
        null,
        "Waiting for the first status check.",
        DateTimeOffset.MinValue,
        false,
        null,
        PayloadDependencies.Evaluate(PayloadCatalogSnapshot.NotChecked, false, false, false, PayloadDependencies.DefaultElfldrPort),
        AppControlStatus.NotChecked);
}

/// <summary>One PS5LM app (title) as the app-control services see it.</summary>
/// <param name="Variant">Which app.</param>
/// <param name="TitleId">The title ID used to launch it.</param>
/// <param name="Name">Text shown to the user.</param>
/// <param name="Installed">Whether an available service lists the title as installed.</param>
/// <param name="State">Whether the title is the foreground app, when a service can tell.</param>
/// <param name="CanLaunch">Whether a Launch action can be offered.</param>
/// <summary>One pinned component that is older on the console than this companion's setup manifest.</summary>
/// <param name="Id">Stable id: <c>pldmgr</c>, a manifest payload id, or a manifest app id.</param>
/// <param name="Name">Text shown to the user.</param>
/// <param name="Pinned">The version this companion pins.</param>
/// <param name="Detail">Why the companion concluded it differs from the pin.</param>
public sealed record ComponentUpdate(string Id, string Name, string Pinned, string Detail);

/// <summary>One boot setting that is off the recommendation this companion writes during setup.</summary>
/// <param name="Id">Stable id, for example <c>autoload-delay</c> or <c>onionhen-kstuff</c>.</param>
/// <param name="Name">Text shown to the user.</param>
/// <param name="Recommended">The value setup would leave in place.</param>
/// <param name="Detail">Why the companion concluded the console is off that recommendation.</param>
public sealed record SettingDrift(string Id, string Name, string Recommended, string Detail);

/// <summary>Live version checks plus the last comparison of stored files with the pinned manifest.</summary>
/// <param name="Outdated">Components that differ from the pin, one row per id.</param>
/// <param name="HashCheckedAt">When stored files were last compared by hash, or null before the first pass.</param>
/// <param name="Checking">A hash comparison is running now.</param>
/// <param name="Failure">Why the last hash comparison could not finish, when it failed.</param>
public sealed record ComponentUpdateStatus(
    IReadOnlyList<ComponentUpdate> Outdated,
    DateTimeOffset? HashCheckedAt,
    bool Checking,
    string? Failure)
{
    /// <summary>Boot settings that differ from the recommendation. Empty until a check that asked for them.</summary>
    public IReadOnlyList<SettingDrift> Settings { get; init; } = [];

    /// <summary>Boot-setting warnings that are not drift, such as a list that was not saved or a switch that could not be confirmed.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public static ComponentUpdateStatus Empty { get; } = new([], null, false, null);
}

public sealed record AppVariantStatus(PS5Variant Variant, string TitleId, string Name, bool Installed, AppRunState State, bool CanLaunch);

/// <summary>What the required VoidShell fork reported about the PS5LM apps.</summary>
/// <param name="Available">Whether VoidShell answered.</param>
/// <param name="Provider">The service used for status and launching, or <see langword="null"/>.</param>
/// <param name="Version">The provider's release identity: VoidShell <c>semver</c> when present, otherwise the frozen legacy <c>version</c>.</param>
/// <param name="Message">Why nothing is available, or a caveat about the state.</param>
/// <param name="Apps">One row per PS5LM variant.</param>
public sealed record AppControlStatus(bool Available, string? Provider, string? Version, string? Message, IReadOnlyList<AppVariantStatus> Apps)
{
    public static AppControlStatus NotChecked { get; } = new(false, null, null, "Not checked yet.", []);
}
