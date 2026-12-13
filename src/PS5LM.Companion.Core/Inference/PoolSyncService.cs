using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.Core.Inference;

public enum PoolSyncStatus
{
    /// <summary>The pool was checked; see the per-console entries.</summary>
    Ok = 0,

    NotFound = 1,

    /// <summary>No console of the pool has the model, so there is nothing to copy.</summary>
    NoModel = 2,

    /// <summary>A console has the model but where it came from is unknown.</summary>
    NoSource = 3,
}

public enum PoolSyncOutcome
{
    /// <summary>The download was queued on this console.</summary>
    Queued = 0,

    /// <summary>The console has the model, or the same download is already running.</summary>
    AlreadyThere = 1,

    Failed = 2,
}

public sealed record PoolSyncEntry(string ConsoleId, PoolSyncOutcome Outcome, string? Message);

public sealed record PoolModel(string FileName, long SizeBytes, IReadOnlyList<string> Holders, bool IsPoolModel, bool HasSource);

/// <param name="Unreachable">Consoles of the pool that could not be listed, so a model missing from the list may only be on one of them.</param>
public sealed record PoolModelsResult(PoolSyncStatus Status, IReadOnlyList<PoolModel> Models, IReadOnlyList<PoolSyncEntry>? Unreachable = null);

public sealed record PoolSyncResult(PoolSyncStatus Status, string? Message, ModelSource? Source, IReadOnlyList<PoolSyncEntry> Consoles);

/// <summary>
/// Brings a pool's consoles to the same model: finds one that has the pool's model, learns where it was
/// downloaded from, and queues the identical download on every other console of the pool.
/// </summary>
public sealed class PoolSyncService(IInferencePoolSource pools, IConsoleRegistry consoles, TransferService transfers)
{
    public async Task<PoolSyncResult> SyncAsync(string alias, string? model, CancellationToken cancellationToken)
    {
        var pool = pools.Find(alias);
        if (pool is null)
        {
            return new PoolSyncResult(PoolSyncStatus.NotFound, "That pool does not exist.", null, []);
        }

        var wanted = string.IsNullOrWhiteSpace(model) ? pool.Model : model.Trim();
        var (entries, listings) = await ScanAsync(pool, cancellationToken);
        var holders = new List<(ConsoleRuntime Console, ModelFile File)>();
        var missing = new List<ConsoleRuntime>();

        foreach (var (runtime, files) in listings)
        {
            var match = files.FirstOrDefault(m => !m.IsProjector && ModelNames.MatchesConfigured(m.AppPath, wanted));
            if (match is null)
            {
                missing.Add(runtime);
            }
            else
            {
                holders.Add((runtime, match));
                entries[runtime.Id] = new PoolSyncEntry(runtime.Id, PoolSyncOutcome.AlreadyThere, null);
            }
        }

        if (holders.Count == 0)
        {
            return new PoolSyncResult(PoolSyncStatus.NoModel, $"No console in this pool has {wanted}, so there is nothing to copy.", null, Ordered(pool, entries));
        }

        if (missing.Count == 0)
        {
            return new PoolSyncResult(PoolSyncStatus.Ok, null, null, Ordered(pool, entries));
        }

        var source = await FindSourceAsync(holders, cancellationToken);
        if (source is null)
        {
            return new PoolSyncResult(
                PoolSyncStatus.NoSource,
                $"Where {holders[0].File.FileName} came from is not recorded. Download it once through the companion or PS5LM's own download list, then try again.",
                null,
                Ordered(pool, entries));
        }

        foreach (var runtime in missing)
        {
            entries[runtime.Id] = await QueueAsync(runtime, source, wanted, cancellationToken);
        }

        return new PoolSyncResult(PoolSyncStatus.Ok, null, source, Ordered(pool, entries));
    }

    /// <summary>Lists every model file found on the pool's reachable consoles, grouped by file name.</summary>
    public async Task<PoolModelsResult> ListAsync(string alias, CancellationToken cancellationToken)
    {
        var pool = pools.Find(alias);
        if (pool is null)
        {
            return new PoolModelsResult(PoolSyncStatus.NotFound, []);
        }

        var (failures, listings) = await ScanAsync(pool, cancellationToken);
        var models = new List<PoolModel>();
        var groups = listings
            .SelectMany(l => l.Files.Where(f => !f.IsProjector).Select(f => (l.Console, File: f)))
            .GroupBy(x => x.File.FileName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            var holders = g.Select(x => x.Console.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Nothing to copy when every configured console has it, so no source is needed.
            var hasSource = holders.Count >= pool.Consoles.Count
                || await FindSourceAsync(g.Select(x => (x.Console, x.File)).ToList(), cancellationToken) is not null;
            models.Add(new PoolModel(
                g.First().File.FileName,
                g.Max(x => x.File.SizeBytes),
                holders,
                g.Any(x => ModelNames.MatchesConfigured(x.File.AppPath, pool.Model)),
                hasSource));
        }

        return new PoolModelsResult(PoolSyncStatus.Ok, models, Ordered(pool, failures));
    }

    private async Task<(Dictionary<string, PoolSyncEntry> Failures, List<(ConsoleRuntime Console, IReadOnlyList<ModelFile> Files)> Listings)> ScanAsync(
        InferencePool pool,
        CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, PoolSyncEntry>(StringComparer.OrdinalIgnoreCase);
        var listings = new List<(ConsoleRuntime, IReadOnlyList<ModelFile>)>();

        foreach (var id in pool.Consoles)
        {
            var runtime = consoles.Find(id);
            if (runtime is null)
            {
                entries[id] = new PoolSyncEntry(id, PoolSyncOutcome.Failed, "That console is not configured.");
                continue;
            }

            try
            {
                var installation = runtime.Status.LastInstallation;
                if (installation?.StateRoot is null)
                {
                    entries[id] = new PoolSyncEntry(id, PoolSyncOutcome.Failed, installation?.Message ?? "The console is not reachable.");
                    continue;
                }

                var models = await runtime.Models.ListAsync(installation, runtime.Store.Current.LoadedModel, cancellationToken);
                listings.Add((runtime, models));
            }
            catch (Exception ex) when (ex is ConsoleUnreachableException or IOException or TimeoutException)
            {
                entries[id] = new PoolSyncEntry(id, PoolSyncOutcome.Failed, ex.Message);
            }
        }

        return (entries, listings);
    }

    private async Task<ModelSource?> FindSourceAsync(List<(ConsoleRuntime Console, ModelFile File)> holders, CancellationToken cancellationToken)
    {
        // The console's own history first: it records exactly what PS5LM downloaded. A name that matches exactly wins
        // over one that differs in case (a repository can carry both), wherever it is recorded: every holder's console
        // history, then the companion's transfer history, is searched for an exact name before a case-only match is
        // considered. A case-only match counts only when all such candidates name one repository and file.
        var caseOnly = new List<ModelSource>();
        foreach (var (console, file) in holders)
        {
            if (console.Status.LastInstallation?.StateRoot is not { } stateRoot)
            {
                continue;
            }

            try
            {
                var recorded = await ModelSources.ReadAsync(console.FileSystem, stateRoot, cancellationToken);
                if (recorded.FirstOrDefault(s => string.Equals(s.FileName, file.FileName, StringComparison.Ordinal)) is { } source)
                {
                    return source;
                }

                caseOnly.AddRange(recorded.Where(s => s.FileName.Equals(file.FileName, StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception ex) when (ex is ConsoleUnreachableException or IOException or TimeoutException)
            {
                // Try the next console that has the model.
            }
        }

        return SourceAcrossHolders(transfers.Snapshot(), holders.Select(h => h.File).ToList(), caseOnly);
    }

    /// <summary>
    /// Falls back to the downloads this companion made itself: an exact file name for any holder first, then a case-only
    /// match, which counts only when <paramref name="caseOnlyFromConsoles"/> and the transfers name one repository and file.
    /// </summary>
    internal static ModelSource? SourceAcrossHolders(IReadOnlyCollection<Transfer> history, IReadOnlyList<ModelFile> holderFiles, List<ModelSource> caseOnlyFromConsoles)
    {
        foreach (var file in holderFiles)
        {
            if (ExactTransfer(history, file) is { } done)
            {
                return done;
            }
        }

        var caseOnly = new List<ModelSource>(caseOnlyFromConsoles);
        foreach (var file in holderFiles)
        {
            caseOnly.AddRange(TransferCandidates(history, file).Select(t => new ModelSource(t.Repo, t.FileName, t.Sha256, t.SizeBytes)));
        }

        return caseOnly.Select(s => (s.Repo, s.FileName)).Distinct().Count() == 1 ? caseOnly[0] : null;
    }

    private static ModelSource? ExactTransfer(IEnumerable<Transfer> transfers, ModelFile file) =>
        TransferCandidates(transfers, file).FirstOrDefault(t => string.Equals(t.FileName, file.FileName, StringComparison.Ordinal)) is { } done
            ? new ModelSource(done.Repo, done.FileName, done.Sha256, done.SizeBytes)
            : null;

    private static List<Transfer> TransferCandidates(IEnumerable<Transfer> transfers, ModelFile file) =>
        transfers
            .Where(t => t.State == TransferState.Completed
                && t.SourceKind == TransferSourceKind.Hub
                && t.FileName.Equals(file.FileName, StringComparison.OrdinalIgnoreCase)
                && (file.SizeBytes <= 0 || t.SizeBytes <= 0 || t.SizeBytes == file.SizeBytes))
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();

    /// <summary>
    /// The newest finished hub download of <paramref name="file"/>, and only one of the same size: an older revision under
    /// the same name would not be identical. An exact file name wins over one that differs in case (another repository can
    /// carry it); a case-only match counts only when every such download names the same repository and file.
    /// </summary>
    internal static ModelSource? SourceFromTransfers(IEnumerable<Transfer> transfers, ModelFile file)
    {
        var candidates = TransferCandidates(transfers, file);
        var done = candidates.FirstOrDefault(t => string.Equals(t.FileName, file.FileName, StringComparison.Ordinal))
            ?? (candidates.Select(t => (t.Repo, t.FileName)).Distinct().Count() == 1 ? candidates[0] : null);
        return done is null ? null : new ModelSource(done.Repo, done.FileName, done.Sha256, done.SizeBytes);
    }

    private async Task<PoolSyncEntry> QueueAsync(ConsoleRuntime runtime, ModelSource source, string configuredModel, CancellationToken cancellationToken)
    {
        try
        {
            // A model configured with a path must land on the storage root that path points into.
            string? targetRoot = null;
            var wanted = configuredModel.Trim().Replace('\\', '/');
            if (wanted.Contains('/', StringComparison.Ordinal))
            {
                var installation = runtime.Status.LastInstallation;
                var targets = installation is null ? [] : await runtime.Models.UploadTargetsAsync(installation, cancellationToken);
                targetRoot = targets.FirstOrDefault(t => $"{t.AppPath.TrimEnd('/')}/{source.FileName}".Equals(wanted, StringComparison.OrdinalIgnoreCase))?.Name;
                if (targetRoot is null)
                {
                    return new PoolSyncEntry(runtime.Id, PoolSyncOutcome.Failed, "The storage location of the configured model is not available for downloads.");
                }
            }

            var (result, _) = await transfers.EnqueueAsync(new TransferRequest(runtime.Id, source.Repo, source.FileName, targetRoot), cancellationToken);
            return result.Outcome switch
            {
                _ when result.Succeeded => new PoolSyncEntry(runtime.Id, PoolSyncOutcome.Queued, null),
                OperationOutcome.Conflict => new PoolSyncEntry(runtime.Id, PoolSyncOutcome.AlreadyThere, result.Message),
                _ => new PoolSyncEntry(runtime.Id, PoolSyncOutcome.Failed, result.Message),
            };
        }
        catch (Exception ex) when (ex is ConsoleUnreachableException or HubUnavailableException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            return new PoolSyncEntry(runtime.Id, PoolSyncOutcome.Failed, ex.Message);
        }
    }

    private static List<PoolSyncEntry> Ordered(InferencePool pool, Dictionary<string, PoolSyncEntry> entries) =>
        pool.Consoles.Where(entries.ContainsKey).Select(id => entries[id]).ToList();
}
