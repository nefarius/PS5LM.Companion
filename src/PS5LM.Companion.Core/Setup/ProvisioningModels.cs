namespace PS5LM.Companion.Core.Setup;

public enum ProvisioningKind
{
    Setup,
    Update,
    FleetUpdate,
}

public enum ProvisioningState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public enum ProvisioningTargetState
{
    Pending,
    Running,
    Done,
    Skipped,
}

public sealed record ProvisioningLogEntry(DateTimeOffset At, string Message);

/// <summary>One console a job works on.</summary>
public sealed record ProvisioningTargetResult(string Label, string Host, string? ConsoleId)
{
    public ProvisioningTargetState State { get; init; } = ProvisioningTargetState.Pending;

    public IReadOnlyList<ReportLine> Lines { get; init; } = [];

    /// <summary>The runner's exit code (0, 2, or 3 for a check that found updates). Null until the target finished.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Why the target was skipped or could not run.</summary>
    public string? Message { get; init; }

    /// <summary>The id the console was registered under after a successful setup.</summary>
    public string? RegisteredConsoleId { get; init; }

    public string? RegistrationError { get; init; }
}

/// <summary>An immutable view of a job at one moment.</summary>
public sealed record ProvisioningJob(
    string Id,
    ProvisioningKind Kind,
    string Title,
    ProvisioningState State,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    IReadOnlyList<ProvisioningLogEntry> Log,
    IReadOnlyList<ProvisioningTargetResult> Targets)
{
    public bool IsActive => State == ProvisioningState.Running;
}

/// <summary>Fresh console setup. Consent for a Payload Manager upgrade is given here, because a job cannot ask mid-run.</summary>
public sealed record ConsoleSetupRequest
{
    public string Host { get; init; } = string.Empty;

    /// <summary>Manifest app id (<c>ps5lm</c> or <c>ps5lmplus</c>); ignored with <see cref="SkipApp"/>.</summary>
    public string? AppId { get; init; }

    public bool SkipApp { get; init; }

    public bool UpgradePayloadManager { get; init; }

    public bool Force { get; init; }

    public int FtpPort { get; init; } = 2121;

    public int ElfldrPort { get; init; } = 9021;

    public string? PayloadManagerUrl { get; init; }

    public int VoidShellPort { get; init; } = 7007;

    /// <summary>Add the console to the companion once setup finished without a failure.</summary>
    public bool RegisterConsole { get; init; }

    public string? ConsoleId { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public string? Location { get; init; }
}

public sealed record ConsoleUpdateRequest
{
    public bool IncludeApps { get; init; }

    public bool IncludeSettings { get; init; }

    public bool CheckOnly { get; init; }

    public bool Restart { get; init; }

    public bool Force { get; init; }

    public bool UpgradePayloadManager { get; init; }

    /// <summary>
    /// With <see cref="IncludeApps"/>: close a running PS5LM / PS5LM Plus app before updating it and relaunch it afterwards.
    /// </summary>
    public bool RestartApps { get; init; }

    /// <summary>Limits the app update to one manifest app id.</summary>
    public string? AppId { get; init; }
}

public sealed record FleetUpdateRequest
{
    /// <summary>Consoles to update. Required: at least one console id.</summary>
    public IReadOnlyList<string> ConsoleIds { get; init; } = [];

    public ConsoleUpdateRequest Options { get; init; } = new();
}

public enum ProvisioningStartStatus
{
    Started,
    Invalid,
    NotFound,
    Conflict,
}

public enum ProvisioningLogLevel
{
    Information,
    Warning,
    Error,
}

public sealed record ProvisioningStartResult(ProvisioningStartStatus Status, string? Message = null, string? JobId = null)
{
    public bool Started => Status == ProvisioningStartStatus.Started;
}
