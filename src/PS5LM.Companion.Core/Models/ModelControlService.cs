using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Status;

namespace PS5LM.Companion.Core.Models;

public enum OperationOutcome
{
    /// <summary>The command was written; the app picks it up within about a second and restarts itself.</summary>
    Accepted = 0,

    /// <summary>Nothing to do: the requested state already holds.</summary>
    NoChange = 1,

    NotFound = 2,

    /// <summary>Another command is still waiting to be consumed, or the file is in use.</summary>
    Conflict = 3,

    /// <summary>The console or the app's state folder cannot be reached right now.</summary>
    Unavailable = 4,

    Invalid = 5,

    /// <summary>The change finished on the console. Unlike <see cref="Accepted"/>, nothing is left for the app to pick up.</summary>
    Completed = 6,
}

public sealed record OperationResult(OperationOutcome Outcome, string? Message = null)
{
    public bool Succeeded => Outcome is OperationOutcome.Accepted or OperationOutcome.NoChange or OperationOutcome.Completed;
}

/// <summary>
/// Loads and unloads models through the command files both apps already poll once a second:
/// <c>load</c> holds the model path as the app sees it, <c>unload</c> holds <c>-</c> (an empty file would be ignored).
/// Deletion removes one catalogued GGUF over FTP and finishes only after the file is gone.
/// </summary>
public sealed class ModelControlService(
    IPS5FileSystem fileSystem,
    ModelCatalog catalog,
    CompanionStatusService statusService,
    CompanionStatusStore store,
    LoadTracker loadTracker,
    TimeSpan loadGrace,
    ConsoleCommandGate? commandGate = null)
{
    // The check for a pending command and the write must not interleave between concurrent requests,
    // including a quit written by the close service for the same console.
    private readonly SemaphoreSlim _commandGate = (commandGate ?? new ConsoleCommandGate()).Semaphore;

    public async Task<OperationResult> LoadAsync(string? appPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appPath))
        {
            return new OperationResult(OperationOutcome.Invalid, "A model path is required.");
        }

        var installation = await InstallationAsync(cancellationToken);
        if (installation?.StateRoot is not { } root)
        {
            return Unavailable(installation);
        }

        // Only paths that really are a model on the console may reach the command file.
        var models = await catalog.ListAsync(installation, store.Current.LoadedModel, cancellationToken);
        var model = models.FirstOrDefault(m => !m.IsProjector && m.AppPath.Equals(appPath, StringComparison.Ordinal));
        if (model is null)
        {
            return new OperationResult(OperationOutcome.NotFound, "That model is not on the console.");
        }

        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            // The pending check, the model check and the write are one request. A connection test must not move the
            // write onto a different machine from the one that was checked.
            await using var address = await fileSystem.HoldAddressAsync(cancellationToken);
            // A pending command (say an unload) may still change what is loaded, so it outranks the no-op.
            if (await CommandPendingAsync(root, cancellationToken))
            {
                return new OperationResult(OperationOutcome.Conflict, "A previous command has not been picked up yet.");
            }

            // The catalog snapshot predates the wait: a close or unload that held the gate may have unloaded the model since.
            if (ModelNames.IsSameModel(store.Current.LoadedModel, model.FileName, model.AppPath))
            {
                return new OperationResult(OperationOutcome.NoChange, "That model is already loaded.");
            }

            // Deletion can win the gate after this request already resolved the catalog entry.
            if (!await fileSystem.FileExistsAsync(model.FtpPath, cancellationToken))
            {
                return new OperationResult(OperationOutcome.NotFound, "That model is not on the console.");
            }

            if (!await ConsoleCommandGate.WriteAtomicAsync(fileSystem, $"{root.FtpPath}/{VariantProfile.LoadCommandFile}", model.AppPath + "\n", cancellationToken))
            {
                return new OperationResult(OperationOutcome.Conflict, "A previous command has not been picked up yet.");
            }

            loadTracker.MarkRequested(model.AppPath, store.Current.LoadedModel);
            store.Update(current =>
            {
                var next = current with { CommandPending = true, LoadingModel = model.AppPath };
                return current.Lifecycle is CompanionLifecycle.Ready or CompanionLifecycle.Generating
                    ? next
                    : next with { Lifecycle = CompanionLifecycle.Loading, Message = null };
            });
            return new OperationResult(OperationOutcome.Accepted, "Load requested; the app restarts to give the model all memory.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    public async Task<OperationResult> UnloadAsync(CancellationToken cancellationToken)
    {
        var installation = await InstallationAsync(cancellationToken);
        if (installation?.StateRoot is not { } root)
        {
            return Unavailable(installation);
        }

        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            await using var address = await fileSystem.HoldAddressAsync(cancellationToken);
            if (await CommandPendingAsync(root, cancellationToken))
            {
                return new OperationResult(OperationOutcome.Conflict, "A previous command has not been picked up yet.");
            }

            if (!await ConsoleCommandGate.WriteAtomicAsync(fileSystem, $"{root.FtpPath}/{VariantProfile.UnloadCommandFile}", "-\n", cancellationToken))
            {
                return new OperationResult(OperationOutcome.Conflict, "A previous command has not been picked up yet.");
            }

            loadTracker.Clear();
            store.Update(current => current with { CommandPending = true, LoadingModel = null });
            return new OperationResult(OperationOutcome.Accepted, "Unload requested; the app restarts without a model.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>Deletes exactly one catalogued GGUF and returns once FTP no longer lists it.</summary>
    public Task<OperationResult> DeleteAsync(string? appPath, CancellationToken cancellationToken) =>
        DeleteAsync(appPath, null, cancellationToken);

    /// <summary>
    /// Deletes exactly one catalogued GGUF. <paramref name="transferInProgress"/> runs under the same gate as load
    /// and unload; return true when an active transfer is writing that file.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(
        string? appPath,
        Func<ModelFile, bool>? transferInProgress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appPath))
        {
            return new OperationResult(OperationOutcome.Invalid, "A model path is required.");
        }

        var installation = await InstallationAsync(cancellationToken);
        if (installation?.StateRoot is not { } root)
        {
            return Unavailable(installation);
        }

        var models = await catalog.ListAsync(installation, store.Current.LoadedModel, cancellationToken);
        var model = models.FirstOrDefault(m => m.AppPath.Equals(appPath, StringComparison.Ordinal));
        if (model is null)
        {
            return new OperationResult(OperationOutcome.NotFound, "That model is not on the console.");
        }

        if (!model.Writable)
        {
            return new OperationResult(OperationOutcome.Invalid, "That location is read-only.");
        }

        await _commandGate.WaitAsync(cancellationToken);
        try
        {
            await using var address = await fileSystem.HoldAddressAsync(cancellationToken);
            if (await CommandPendingAsync(root, cancellationToken))
            {
                return new OperationResult(OperationOutcome.Conflict, "A previous command has not been picked up yet.");
            }

            if (transferInProgress?.Invoke(model) == true)
            {
                return new OperationResult(OperationOutcome.Conflict, "That file is being transferred.");
            }

            // The stored snapshot can be a poll behind a load started on the console. Read it again before deciding.
            var status = await statusService.RefreshAsync(cancellationToken);
            // Loading alone is enough to refuse deletion. No model identity is available yet.
            if (status.Lifecycle == CompanionLifecycle.Loading)
            {
                store.Publish(status);
                return new OperationResult(OperationOutcome.Conflict, "Wait until the console finishes loading before deleting a model.");
            }

            if (!fileSystem.MatchesPeer(status))
            {
                return new OperationResult(OperationOutcome.Unavailable, status.Lifecycle == CompanionLifecycle.AppAvailableNoModel
                    ? "Close the app and check direct access to VoidShell. Retry Delete once it confirms neither PS5LM nor PS5LM Plus is running."
                    : "Could not verify the loaded model on the FTP console. Check direct access to llama-server.");
            }

            store.Publish(status);

            var loading = loadTracker.IsLoading(loadGrace);
            if (model.IsProjector)
            {
                if (!string.IsNullOrEmpty(status.LoadedModel) || loading)
                {
                    return new OperationResult(OperationOutcome.Conflict, "Unload the model before deleting a vision projector.");
                }
            }
            else if (IsProtectedLoadedModel(status.LoadedModel, model, models)
                     || (loading && ModelNames.IsSameModel(loadTracker.RequestedModel, model.FileName, model.AppPath)))
            {
                return new OperationResult(OperationOutcome.Conflict, "Unload the model before deleting it.");
            }

            if (!await fileSystem.FileExistsAsync(model.FtpPath, cancellationToken))
            {
                return new OperationResult(OperationOutcome.NotFound, "That model is not on the console.");
            }

            await fileSystem.DeleteAsync(model.FtpPath, cancellationToken);
            if (await fileSystem.FileExistsAsync(model.FtpPath, cancellationToken))
            {
                return new OperationResult(OperationOutcome.Unavailable, "The file is still on the console.");
            }

            return new OperationResult(
                OperationOutcome.Completed,
                "Deleted the file. Restart the PS5 app so its model list drops it.");
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task<Installation?> InstallationAsync(CancellationToken cancellationToken)
    {
        if (statusService.LastInstallation is null)
        {
            await statusService.RefreshAsync(cancellationToken);
        }

        return statusService.LastInstallation;
    }

    /// <summary>
    /// A full reported path protects that path. One catalogued model with a bare name is that model. Several models
    /// with the bare name are all protected until the console reports a full path or the model is unloaded.
    /// </summary>
    private static bool IsProtectedLoadedModel(string? loadedId, ModelFile model, IReadOnlyList<ModelFile> models)
    {
        if (string.IsNullOrEmpty(loadedId))
        {
            return false;
        }

        var normalized = loadedId.Replace('\\', '/');
        if (normalized.Contains('/', StringComparison.Ordinal))
        {
            return ModelNames.IsSameModel(normalized, model.FileName, model.AppPath);
        }

        var matches = models
            .Where(m => !m.IsProjector && m.FileName.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count == 1
            ? ModelNames.IsSameModel(matches[0].AppPath, model.FileName, model.AppPath)
            : matches.Any(m => m.AppPath.Equals(model.AppPath, StringComparison.Ordinal));
    }

    private Task<bool> CommandPendingAsync(StorageRoot root, CancellationToken cancellationToken) =>
        ConsoleCommandGate.IsPendingAsync(fileSystem, root, cancellationToken);

    private static OperationResult Unavailable(Installation? installation) =>
        new(OperationOutcome.Unavailable, installation?.Message ?? "The console is not reachable.");
}
