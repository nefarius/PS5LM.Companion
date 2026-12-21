using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Launches PS5LM or PS5LM Plus through the required VoidShell fork. A VoidShell answer that omits the title is
/// final. Only a title the chosen service lists as installed is launched, and a second request while one runs is
/// refused.
/// </summary>
public sealed class AppLaunchService(
    IReadOnlyList<IAppControlProvider> providers,
    CompanionStatusService status,
    CompanionStatusStore store,
    IPeerPin? peer = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<OperationResult> LaunchAsync(PS5Variant variant, CancellationToken cancellationToken)
    {
        if (VariantProfile.For(variant) is not { } profile)
        {
            return new OperationResult(OperationOutcome.Invalid, "Choose PS5LM or PS5LM Plus.");
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return new OperationResult(OperationOutcome.Conflict, "An app launch is already in progress.");
        }

        try
        {
            // The library check and the launch POST stay on the peer this call started with. A console edit during
            // the launch must not deliver the POST to a machine whose library was not the one just read.
            if (peer is null)
            {
                return await LaunchCoreAsync(profile, cancellationToken);
            }

            OperationResult? pinned = null;
            await peer.RunAsync(async token => pinned = await LaunchCoreAsync(profile, token), cancellationToken);
            return pinned ?? new OperationResult(OperationOutcome.Unavailable, "The fixed VoidShell fork is not reachable.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<OperationResult> LaunchCoreAsync(VariantProfile profile, CancellationToken cancellationToken)
    {
        var reachable = false;
        foreach (var provider in providers.OrderBy(p => p.Kind))
        {
            var snapshot = await provider.ProbeAsync(cancellationToken);
            if (!snapshot.Available)
            {
                continue;
            }

            reachable = true;
            if (!snapshot.InstalledTitleIds.Contains(profile.TitleId, StringComparer.OrdinalIgnoreCase))
            {
                if (provider.Kind == AppProviderKind.VoidShell)
                {
                    return new OperationResult(OperationOutcome.NotFound, $"{profile.DisplayName} ({profile.TitleId}) is not installed on the console.");
                }

                continue;
            }

            var result = await provider.LaunchAsync(profile.TitleId, cancellationToken);
            if (!result.Dispatched)
            {
                reachable = false;
                continue;
            }

            if (!result.Accepted)
            {
                var outcome = result.Conflict ? OperationOutcome.Conflict : OperationOutcome.Unavailable;
                return new OperationResult(outcome, $"{ProviderLabel(provider.Kind)} could not launch {profile.DisplayName}: {result.Message}");
            }

            store.Publish(await status.RefreshAsync(cancellationToken));
            if (result.AlreadyRunning)
            {
                return new OperationResult(OperationOutcome.NoChange, $"{profile.DisplayName} ({profile.TitleId}) is already running.");
            }

            if (result.Confirmed)
            {
                return new OperationResult(OperationOutcome.Completed, $"{ProviderLabel(provider.Kind)} launched {profile.DisplayName} ({profile.TitleId}).");
            }

            return new OperationResult(
                OperationOutcome.Accepted,
                $"{ProviderLabel(provider.Kind)} accepted the launch of {profile.DisplayName} ({profile.TitleId}). {result.Message}".TrimEnd());
        }

        return reachable
            ? new OperationResult(OperationOutcome.NotFound, $"{profile.DisplayName} ({profile.TitleId}) is not installed on the console.")
            : new OperationResult(OperationOutcome.Unavailable, "The fixed VoidShell fork is not reachable.");
    }

    private static string ProviderLabel(AppProviderKind kind) => kind.ToString();
}
