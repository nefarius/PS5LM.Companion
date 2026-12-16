namespace PS5LM.Companion.Core.Setup;

/// <summary>
/// Refuses a launch that would put two kstuffs on the kernel, or start OnionHEN v1.x without kstuff.
/// Read fresh on every call: a payload can start or stop between an upload and the launch that follows it.
/// </summary>
public static class KstuffGuard
{
    public static readonly string[] KstuffProcesses = ["kstuff.elf", "kstuff-lite.elf"];

    public static readonly string[] OnionProcesses = ["onion_daemon.elf", "onion_util.elf"];

    /// <summary>
    /// Null when <paramref name="payload"/> may be sent. Otherwise the reason it must not be.
    /// <paramref name="selectedOnion"/> is the stored OnionHEN entry that will actually be sent. Setup and update
    /// leave it null and keep resolving the stored copy themselves. A dashboard launch passes the slot it selected,
    /// so a second repository entry is not verified in its place.
    /// </summary>
    public static async Task<string?> RefusalAsync(
        ManifestPayload payload,
        SetupManifest manifest,
        SetupServices services,
        int ftpPort,
        CancellationToken cancellationToken,
        bool uploadedOnionHen = false,
        OnionHenKstuffMode? mode = null,
        ManagedPayload? selectedOnion = null)
    {
        var kind = Kind(payload.Id);
        if (kind == PayloadKind.Other)
        {
            return null;
        }

        var processes = await services.Manager.GetProcessesAsync(cancellationToken);
        if (processes is null)
        {
            return $"{payload.Name} was not launched: Payload Manager's process list could not be read, so it is unknown whether another kstuff is running.";
        }

        var kstuffRunning = Running(processes, KstuffProcesses);
        var onionRunning = Running(processes, OnionProcesses);
        var inventory = await services.Manager.ListPayloadsAsync(cancellationToken);
        // kstuff-lite still checks the OnionHEN that is already stored, not a slot this call is about to launch.
        var onion = kind == PayloadKind.OnionHen && selectedOnion is not null
            ? selectedOnion
            : FindStoredOnion(manifest, inventory);
        var onionMode = mode ?? await BootSettings.ResolveOnionHenKstuffModeAsync(
            manifest, onion, services, ftpPort, cancellationToken, uploadedOnionHen);
        if (kind == PayloadKind.Kstuff)
        {
            if (kstuffRunning)
            {
                return "kstuff-lite was not launched: a kstuff process is already running. A second kstuff panics the kernel.";
            }

            // The stored ELF is what a later launch would load; the live process may still be an older build.
            var runningMode = onionRunning
                ? BootSettings.ResolveRunningOnionHenKstuffMode(inventory, uploadedOnionHen, onionMode)
                : onionMode;
            if (onionRunning
                && runningMode != OnionHenKstuffMode.ExternalRequired
                && await BundledMayLoadAsync(services, ftpPort, cancellationToken))
            {
                return "kstuff-lite was not launched: OnionHEN is running and its bundled kstuff is not confirmed off. A second kstuff panics the kernel.";
            }

            return null;
        }

        if (onionMode == OnionHenKstuffMode.ExternalRequired)
        {
            return kstuffRunning
                ? null
                : "OnionHEN was not launched: OnionHEN v1.0 or newer does not bundle kstuff. Load kstuff-lite first.";
        }

        if (onionMode == OnionHenKstuffMode.BundledLegacy)
        {
            return kstuffRunning
                ? "OnionHEN was not launched: kstuff is already running and this OnionHEN always loads its bundled copy. Reboot the console, then run setup again."
                : null;
        }

        if (onionMode == OnionHenKstuffMode.Unverified)
        {
            if (!kstuffRunning)
            {
                var storedOnion = onion;
                if (storedOnion is not null
                    && await services.Probe.PortOpenAsync(ftpPort, cancellationToken))
                {
                    var configMissing = await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, 4 * 1024 * 1024, cancellationToken) is null;
                    if (configMissing && BootSettings.SlotSuggestsBundledLegacy(storedOnion.Slot))
                    {
                        return null;
                    }

                    if (configMissing
                        && BootSettings.ClassifyManifest(manifest) == OnionHenKstuffMode.BundledConfigurable
                        && BootSettings.SlotSuggestsBundledConfigurable(storedOnion.Slot))
                    {
                        // Payload Manager can still load the ELF when FTP cannot hash it: let a pinned v0.9.x create config.ini alone.
                        return null;
                    }
                }

                return "OnionHEN was not launched: the stored OnionHEN build could not be verified over FTP. Restore read access so the ELF can be verified or replaced before loading OnionHEN.";
            }

            // A config key is not evidence about the stored ELF while it is unverified: builds older than 0.9.0
            // ignore `autoload = false` and bundle their own kstuff.
            return "OnionHEN was not launched: the stored OnionHEN build could not be verified over FTP while kstuff is running. Restore read access so update can verify or replace the ELF before loading OnionHEN.";
        }

        if (kstuffRunning && await BundledMayLoadAsync(services, ftpPort, cancellationToken))
        {
            return "OnionHEN was not launched: kstuff is already running and OnionHEN's bundled kstuff is not confirmed off. Reboot the console, then run setup again.";
        }

        return null;
    }

    private static ManagedPayload? FindStoredOnion(SetupManifest manifest, IReadOnlyList<ManagedPayload> inventory)
    {
        var onionPayload = manifest.Payloads.FirstOrDefault(payload =>
            payload.Id.Equals(BootSettings.OnionHenPayloadId, StringComparison.OrdinalIgnoreCase));
        return onionPayload is null ? null : SetupRunner.FindStored(inventory, onionPayload);
    }

    private static async Task<bool> BundledMayLoadAsync(SetupServices services, int ftpPort, CancellationToken cancellationToken)
    {
        if (!await services.Probe.PortOpenAsync(ftpPort, cancellationToken))
        {
            return true;
        }

        return !await BundledConfirmedOffAsync(services, ftpPort, cancellationToken);
    }

    private static async Task<bool> BundledConfirmedOffAsync(SetupServices services, int ftpPort, CancellationToken cancellationToken)
    {
        var text = await services.Files.ReadTextAsync(BootSettings.OnionConfigPath, 4 * 1024 * 1024, cancellationToken);
        return text is not null
            && OnionHenConfigEditor.TryGetValue(text, OnionHenConfigEditor.KstuffSection, OnionHenConfigEditor.KstuffAutoloadKey, out var value)
            && value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Running(IReadOnlySet<string> processes, IReadOnlyList<string> names) =>
        names.Any(name => processes.Contains(name) || processes.Any(process => process.Equals(name, StringComparison.OrdinalIgnoreCase)));

    private static PayloadKind Kind(string id)
    {
        if (id.Equals(BootSettings.KstuffPayloadId, StringComparison.OrdinalIgnoreCase))
        {
            return PayloadKind.Kstuff;
        }

        if (id.Equals(BootSettings.OnionHenPayloadId, StringComparison.OrdinalIgnoreCase))
        {
            return PayloadKind.OnionHen;
        }

        return PayloadKind.Other;
    }

    private enum PayloadKind
    {
        Other,
        Kstuff,
        OnionHen,
    }
}
