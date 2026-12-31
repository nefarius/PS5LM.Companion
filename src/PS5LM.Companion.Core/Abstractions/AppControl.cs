using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Abstractions;

/// <summary>The services that can list and launch the console's titles.</summary>
public enum AppProviderKind
{
    /// <summary>Required nefarius VoidShell fork: title library, running title, firmware and launching. Setup uses port 7007.</summary>
    VoidShell = 0,
}

/// <summary>What one app-control service reported on one probe.</summary>
/// <param name="Kind">Which service.</param>
/// <param name="Available">Whether it answered.</param>
/// <param name="Version">Legacy VoidShell <c>version</c> text (<c>V1.1</c>, frozen and deprecated), when reported.</param>
/// <param name="InstalledTitleIds">Title IDs it lists as installed.</param>
/// <param name="RunningKnown">Whether <paramref name="ActiveTitleId"/> is meaningful (null then means nothing runs).</param>
/// <param name="ActiveTitleId">The running (or, for upstream VoidShell, foreground) title as the service reported it, possibly truncated.</param>
/// <param name="Message">Why it is unavailable, when it is.</param>
/// <param name="Firmware">The console's system software version (e.g. <c>13.40</c>), when the service reports it.</param>
/// <param name="SemVer">The canonical VoidShell SemVer (e.g. <c>1.2.0</c> or <c>1.1.1-nefarius.5</c>); null on upstream builds, which only report the frozen <c>V1.1</c>.</param>
public sealed record AppProviderSnapshot(
    AppProviderKind Kind,
    bool Available,
    string? Version,
    IReadOnlyList<string> InstalledTitleIds,
    bool RunningKnown,
    string? ActiveTitleId,
    string? Message,
    string? Firmware = null,
    string? SemVer = null)
{
    public static AppProviderSnapshot Unavailable(AppProviderKind kind, string? message = null) =>
        new(kind, false, null, [], false, null, message);
}

/// <summary>Outcome of one launch request to a service.</summary>
/// <param name="Dispatched">Whether the request reached the service. False lets the caller try another one.</param>
/// <param name="Accepted">Whether the service accepted the launch. A confirmed start, an already-running title, and a queued request from an older VoidShell all count.</param>
/// <param name="Message">What the service reported, shown to the caller.</param>
/// <param name="Confirmed">Whether VoidShell reported <c>confirmed: true</c>. False on builds that only queue the title.</param>
/// <param name="AlreadyRunning">Whether VoidShell reported the title was already the running big app.</param>
/// <param name="Conflict">Whether VoidShell refused because another synchronous launch is already waiting.</param>
public sealed record AppLaunchResult(
    bool Dispatched,
    bool Accepted,
    string Message,
    bool Confirmed = false,
    bool AlreadyRunning = false,
    bool Conflict = false);

/// <summary>Lists and launches titles through the required VoidShell fork.</summary>
public interface IAppControlProvider
{
    AppProviderKind Kind { get; }

    /// <summary>Never throws for an unreachable service: that is an unavailable snapshot.</summary>
    Task<AppProviderSnapshot> ProbeAsync(CancellationToken cancellationToken);

    Task<AppLaunchResult> LaunchAsync(string titleId, CancellationToken cancellationToken);

    /// <summary>Drops any cached library so the next probe reads it again. Default is a no-op.</summary>
    void InvalidateCache()
    {
    }
}
