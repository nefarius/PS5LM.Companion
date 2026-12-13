using System.Globalization;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Inference;

namespace PS5LM.Companion.Infrastructure.Persistence;

/// <summary>User-added inference pools in a JSON file, replaced atomically.</summary>
public sealed partial class JsonInferencePoolStore(string path, ILogger<JsonInferencePoolStore> logger, IConsoleRegistry consoles) : IInferencePoolStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Lock _gate = new();
    private readonly List<Entry> _withheld = [];

    /// <summary>Set when the file could neither be read nor moved aside: saving would overwrite pools nobody has seen.</summary>
    private bool _unsafeToSave;

    public IReadOnlyList<StoredInferencePool> Load()
    {
        // The whole load runs under the lock, so a save cannot slip in between reading the file and recording
        // which entries were withheld (it would write the previous withheld list over the new one).
        lock (_gate)
        {
            _withheld.Clear();
            _unsafeToSave = false;
            if (!File.Exists(path))
            {
                return [];
            }

            List<Entry?>? entries;
            try
            {
                entries = JsonSerializer.Deserialize<List<Entry?>>(File.ReadAllText(path), Json);
            }
            catch (JsonException ex)
            {
                LogUnreadable(ex, path);
                PreserveUnreadable();
                return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked or unreadable right now: nothing is loaded, and nothing may be saved over what is there.
                LogUnreadable(ex, path);
                _unsafeToSave = true;
                return [];
            }

            var pools = new List<StoredInferencePool>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries ?? [])
            {
                if (entry is null)
                {
                    continue;
                }

                var alias = entry.Alias?.Trim().ToLowerInvariant() ?? "";
                var consoleIds = entry.Consoles ?? [];
                var errors = InferencePoolRules.Errors(alias, entry.Model, consoleIds, id => consoles.Find(id) is not null, entry.AlternateNames);
                if (errors.Count > 0)
                {
                    LogSkipped(alias.Length == 0 ? "(missing alias)" : alias, string.Join(" ", errors));
                    _withheld.Add(entry);
                    continue;
                }

                if (!seen.Add(alias))
                {
                    LogSkipped(alias, "another stored pool already uses that alias.");
                    continue;
                }

                pools.Add(new StoredInferencePool(alias, entry.Model!.Trim(), consoleIds.Select(id => id.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList(), InferencePoolRules.NormalizeNames(entry.AlternateNames)));
            }

            return pools;
        }
    }

    public void Save(IReadOnlyList<StoredInferencePool> pools)
    {
        lock (_gate)
        {
            if (_unsafeToSave)
            {
                throw new IOException($"The stored pool file {path} could not be read or moved aside, so it was left untouched. Fix or remove it, then restart.");
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(directory);
            var aliases = new HashSet<string>(pools.Select(pool => pool.Alias), StringComparer.OrdinalIgnoreCase);
            var kept = _withheld.Where(entry => entry.Alias is null || !aliases.Contains(entry.Alias.Trim())).ToList();
            var document = pools
                .Select(pool => new Entry(pool.Alias, pool.Model, pool.Consoles.ToList(), pool.AlternateNames?.ToList()))
                .Concat(kept)
                .ToList();
            try
            {
                AtomicFile.WriteAllText(path, JsonSerializer.Serialize(document, Json));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSaveFailed(ex, path, pools.Count);
                throw;
            }

            _withheld.Clear();
            _withheld.AddRange(kept);
        }
    }

    /// <summary>
    /// Moves a corrupt file aside under a name nothing else uses. When that fails the file stays and saving is refused,
    /// so an empty list is not written over it.
    /// </summary>
    private void PreserveUnreadable()
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            File.Move(path, $"{path}.{stamp}.{Guid.NewGuid():N}.unreadable");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogPreserveFailed(ex, path);
            _unsafeToSave = true;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not save {Count} inference pool(s) to {Path}")]
    private partial void LogSaveFailed(Exception exception, string path, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read {Path}; no stored inference pools were loaded")]
    private partial void LogUnreadable(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not move the unreadable inference pool file {Path} aside; it will not be overwritten")]
    private partial void LogPreserveFailed(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored inference pool {Alias} was skipped: {Reason}")]
    private partial void LogSkipped(string alias, string reason);

    private sealed record Entry(string? Alias, string? Model, List<string>? Consoles, List<string>? AlternateNames = null);
}
