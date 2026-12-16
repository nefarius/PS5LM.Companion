using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Setup;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Launches one installed payload through Payload Manager. A second request while one is running is refused,
/// kstuff/OnionHEN safety checks run before sending those payloads, and the status store is refreshed after a
/// transfer so the dashboard does not wait for the next poll.
/// </summary>
public sealed class DependencyLaunchService(
    PS5Options options,
    IPayloadCatalog catalog,
    IPayloadLauncher launcher,
    IElfldrProbe elfldr,
    CompanionStatusService status,
    CompanionStatusStore store,
    SetupManifest? manifest = null,
    SetupServices? setupServices = null)
{
    private static readonly string[] EtaHenProcesses = ["etahen.elf", "daemon.elf", "util.elf"];

    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<OperationResult> LaunchAsync(string? id, CancellationToken cancellationToken)
    {
        if (string.Equals(id, PayloadDependencies.ManagerId, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationResult(OperationOutcome.Invalid, "Payload Manager cannot launch itself.");
        }

        if (string.Equals(id, PayloadDependencies.Exporter, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationResult(OperationOutcome.Invalid, "ps5-exporter is bundled with PS5LM Plus and is not launched separately.");
        }

        if (string.Equals(id, PayloadDependencies.Elfldr, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationResult(OperationOutcome.Invalid, PayloadDependencies.ElfldrBootstrap(options.ElfldrPort));
        }

        if (!PayloadDependencies.TryGetLaunchable(id, out var name))
        {
            return new OperationResult(OperationOutcome.NotFound, "That payload is not one of the dependencies the companion can launch.");
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return new OperationResult(OperationOutcome.Conflict, "A payload launch is already in progress.");
        }

        try
        {
            var snapshot = await catalog.ReadAsync(cancellationToken);
            if (!snapshot.Available)
            {
                return new OperationResult(OperationOutcome.Unavailable, snapshot.Message ?? "Payload Manager is not reachable.");
            }

            var payload = PayloadDependencies.SelectInstalled(snapshot.Installed, id!, snapshot.LaunchRecordedSlots);
            if (payload is null)
            {
                return new OperationResult(OperationOutcome.NotFound, $"{name} is not installed in Payload Manager.");
            }

            if (payload.Id.Equals(PayloadDependencies.ManagerId, StringComparison.OrdinalIgnoreCase))
            {
                return new OperationResult(OperationOutcome.Invalid, "Payload Manager cannot launch itself.");
            }

            if (!PayloadDependencies.IsSafeSlot(payload.Slot))
            {
                return new OperationResult(OperationOutcome.Invalid, "The installed payload slot is not valid.");
            }

            if (await CheckSafetyAsync(payload, snapshot.RunningProcesses, cancellationToken) is { } blocked)
            {
                return blocked;
            }

            if (!await elfldr.IsListeningAsync(cancellationToken))
            {
                return new OperationResult(OperationOutcome.Unavailable, PayloadDependencies.ElfldrBootstrap(options.ElfldrPort));
            }

            var launched = await launcher.LaunchAsync(payload.Slot, cancellationToken);
            if (!launched.Accepted)
            {
                var outcome = launched.StatusCode switch
                {
                    404 => OperationOutcome.NotFound,
                    400 => OperationOutcome.Invalid,
                    _ => OperationOutcome.Unavailable,
                };
                return new OperationResult(outcome, launched.Message);
            }

            store.Publish(await status.RefreshAsync(cancellationToken));
            return new OperationResult(
                OperationOutcome.Accepted,
                $"Payload Manager transferred {name} to elfldr. That confirms the hand-off, not that the payload finished starting.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<OperationResult?> CheckSafetyAsync(
        InstalledPayload payload,
        IReadOnlySet<string>? runningProcesses,
        CancellationToken cancellationToken)
    {
        var isKstuff = payload.Id.Equals(PayloadDependencies.KstuffLite, StringComparison.OrdinalIgnoreCase);
        var isOnion = payload.Id.Equals(PayloadDependencies.OnionHen, StringComparison.OrdinalIgnoreCase);
        var isEtaHen = payload.Id.Equals(PayloadDependencies.EtaHen, StringComparison.OrdinalIgnoreCase);

        if (isKstuff && HasAnyProcess(runningProcesses, KstuffGuard.KstuffProcesses))
        {
            return new OperationResult(
                OperationOutcome.Conflict,
                "kstuff-lite was not launched: a kstuff process is already running. A second kstuff panics the kernel.");
        }

        if (isOnion && HasAnyProcess(runningProcesses, KstuffGuard.OnionProcesses))
        {
            return new OperationResult(OperationOutcome.Conflict, "OnionHEN is already running.");
        }

        if (isEtaHen && HasAnyProcess(runningProcesses, EtaHenProcesses))
        {
            return new OperationResult(OperationOutcome.Conflict, "etaHEN is already running.");
        }

        if ((isKstuff || isOnion) && manifest is not null && setupServices is not null)
        {
            var manifestPayload = manifest.Payloads.FirstOrDefault(item =>
                item.Id.Equals(payload.Id, StringComparison.OrdinalIgnoreCase));
            if (manifestPayload is not null)
            {
                try
                {
                    var selectedOnion = isOnion
                        ? await SelectedOnionAsync(payload.Slot, cancellationToken)
                        : null;
                    if (isOnion && selectedOnion is null)
                    {
                        return new OperationResult(
                            OperationOutcome.Conflict,
                            "OnionHEN was not launched: the selected slot is no longer listed in Payload Manager.");
                    }

                    var refusal = await KstuffGuard.RefusalAsync(
                        manifestPayload,
                        manifest,
                        setupServices,
                        options.FtpPort,
                        cancellationToken,
                        selectedOnion: selectedOnion);
                    if (refusal is not null)
                    {
                        return new OperationResult(OperationOutcome.Conflict, refusal);
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return new OperationResult(
                        OperationOutcome.Unavailable,
                        $"{manifestPayload.Name} was not launched: could not complete the kstuff safety check.");
                }
            }
        }

        return null;
    }

    /// <summary>The inventory row for the slot about to be sent, or null when that slot is gone.</summary>
    private async Task<ManagedPayload?> SelectedOnionAsync(string slot, CancellationToken cancellationToken)
    {
        var inventory = await setupServices!.Manager.ListPayloadsAsync(cancellationToken);
        return inventory.FirstOrDefault(item => item.Slot.Equals(slot, StringComparison.Ordinal));
    }

    private static bool HasAnyProcess(IReadOnlySet<string>? runningProcesses, IReadOnlyList<string> names) =>
        runningProcesses is not null
        && names.Any(name => runningProcesses.Contains(name)
            || runningProcesses.Any(process => process.Equals(name, StringComparison.OrdinalIgnoreCase)));
}
