using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Setup;

/// <summary>What the person asked <c>update</c> to do.</summary>
/// <param name="Host">Console IP or host name.</param>
/// <param name="AppId">Limits the app update to one manifest app id; null means every installed variant.</param>
public sealed record UpdateOptions(string Host, string? AppId = null)
{
    /// <summary>Also update the installed PS5LM / PS5LM Plus app.</summary>
    public bool IncludeApps { get; init; }

    /// <summary>
    /// Compare the autoload list, countdown and OnionHEN bundled-kstuff switch with the recommendation, and
    /// rewrite them unless <see cref="CheckOnly"/> is set.
    /// </summary>
    public bool IncludeSettings { get; init; }

    /// <summary>Report what is out of date and change nothing.</summary>
    public bool CheckOnly { get; init; }

    public bool UpgradePayloadManager { get; init; }

    /// <summary>Replace an updated payload that is still running (a <c>pidFile</c>, or one that stops its own old copy when launched).</summary>
    public bool Restart { get; init; }

    /// <summary>
    /// When the stored VoidShell ELF already matches the pin, still compare the live SemVer.
    /// CLI <c>update --check</c> and the web check-only run leave this on. The background hash pass turns it off
    /// so a live-version finding is not cached in the hash snapshot; <c>ComponentUpdates.Live</c> already flags that.
    /// </summary>
    public bool CheckRunningPayloads { get; init; } = true;

    /// <summary>Replace an installed app that is newer than the pin. Without this, a newer app is left in place.</summary>
    public bool Force { get; init; }

    /// <summary>
    /// With <see cref="IncludeApps"/>: close a running PS5LM / PS5LM Plus app before overwriting it, then relaunch
    /// that same app after payload restarts. Off by default so a CLI or API caller has to ask.
    /// </summary>
    public bool RestartApps { get; init; }

    public int FtpPort { get; init; } = 2121;

    public int ElfldrPort { get; init; } = 9021;

    public int PayloadManagerPort { get; init; } = 8084;

    public int VoidShellPort { get; init; } = 7007;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Replaces every wait timeout and pause; tests use a few milliseconds.</summary>
    public TimeSpan? WaitOverride { get; init; }

    internal SetupOptions ToSetupOptions() => new(Host, AppId)
    {
        UpgradePayloadManager = UpgradePayloadManager,
        Force = Force,
        ReplaceDifferentApp = true,
        SkipApp = true,
        FtpPort = FtpPort,
        ElfldrPort = ElfldrPort,
        PayloadManagerPort = PayloadManagerPort,
        VoidShellPort = VoidShellPort,
        PollInterval = PollInterval,
        WaitOverride = WaitOverride,
    };
}

/// <summary>
/// The outcome of an update run. Exit code 2 when anything failed, 3 when <c>--check</c> found updates, else 0.
/// </summary>
public sealed record UpdateReport(IReadOnlyList<ReportLine> Lines, bool CheckOnly, int Pending, IReadOnlyList<ComponentUpdate> Updates)
{
    /// <summary>Boot settings that differ from the recommendation. Empty when the run did not ask about them.</summary>
    public IReadOnlyList<SettingDrift> Settings { get; init; } = [];

    /// <summary>Boot-setting warnings that are not drift, such as a switch that could not be confirmed.</summary>
    public IReadOnlyList<string> SettingWarnings { get; init; } = [];

    public int ExitCode =>
        Lines.Any(line => line.Status == SetupStatus.Fail) ? 2
        : CheckOnly && Pending > 0 ? 3
        : 0;
}
