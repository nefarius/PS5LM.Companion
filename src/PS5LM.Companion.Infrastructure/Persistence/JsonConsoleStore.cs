using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;

namespace PS5LM.Companion.Infrastructure.Persistence;

/// <summary>User-added consoles in a JSON file, replaced atomically so a crash never truncates it.</summary>
public sealed partial class JsonConsoleStore(string path, ILogger<JsonConsoleStore> logger) : IConsoleStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _gate = new();

    public IReadOnlyList<StoredConsole> Load()
    {
        if (!File.Exists(path))
        {
            return [];
        }

        JsonArray? nodes;
        lock (_gate)
        {
            try
            {
                nodes = JsonNode.Parse(File.ReadAllText(path)) as JsonArray
                        ?? throw new JsonException("The root of the console file is not an array.");
            }
            catch (JsonException ex)
            {
                LogUnreadable(ex, path);
                TryPreserveUnreadable();
                return [];
            }
        }

        var consoles = new List<StoredConsole>();
        foreach (var node in nodes)
        {
            // Entries are read one by one so a single malformed one (a numeric host, say) never hides its siblings.
            Entry? entry;
            try
            {
                entry = node?.Deserialize<Entry>(Json);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                LogSkipped("(unreadable entry)", ex.Message);
                continue;
            }

            if (entry is null)
            {
                continue;
            }

            var id = entry.Id?.Trim().ToLowerInvariant() ?? "";
            if (entry.Options is null)
            {
                LogSkipped(id.Length == 0 ? "(missing id)" : id, "it has no settings");
                continue;
            }

            var errors = ConsoleSettings.Errors(id, entry.Options);
            if (errors.Count > 0)
            {
                LogSkipped(id.Length == 0 ? "(missing id)" : id, string.Join(" ", errors));
                continue;
            }

            consoles.Add(new StoredConsole(id, entry.Options));
        }

        return consoles;
    }

    public void Save(IReadOnlyList<StoredConsole> consoles)
    {
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(directory);
            try
            {
                var array = new JsonArray();
                foreach (var console in consoles)
                {
                    array.Add(JsonSerializer.SerializeToNode(console, Json));
                }

                foreach (var raw in RejectedEntries(consoles))
                {
                    array.Add(raw);
                }

                AtomicFile.WriteAllText(path, array.ToJsonString(Json));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogSaveFailed(ex, path, consoles.Count);
                throw;
            }
        }
    }

    /// <summary>
    /// Entries in the current file that <see cref="Load"/> skips (a host that fails the current validation, say) and
    /// that the saved list does not replace. They are written back untouched so an edit never drops a console
    /// the user once added; fixing or deleting them is a manual edit of the file.
    /// </summary>
    private List<JsonNode> RejectedEntries(IReadOnlyList<StoredConsole> saved)
    {
        var kept = new List<JsonNode>();
        if (!File.Exists(path))
        {
            return kept;
        }

        JsonArray? existing;
        try
        {
            existing = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return kept;
        }

        var savedIds = saved.Select(console => console.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var node in existing ?? [])
        {
            if (node is null)
            {
                continue;
            }

            Entry? entry;
            try
            {
                entry = node.Deserialize<Entry>(Json);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                entry = null;
            }

            // The id is read from the raw node too: an entry whose settings fail to convert still names its console.
            var id = (entry?.Id ?? RawId(node))?.Trim().ToLowerInvariant() ?? "";
            var valid = entry?.Options is not null && ConsoleSettings.Errors(id, entry.Options).Count == 0;
            if (valid || (id.Length > 0 && savedIds.Contains(id)))
            {
                continue;
            }

            LogKeptRejected(id.Length == 0 ? "(missing id)" : id, path);
            kept.Add(node.DeepClone());
        }

        return kept;
    }

    /// <summary>
    /// The string <c>id</c> of a raw entry, matched case-insensitively like the serializer does. With several spellings
    /// (<c>id</c>, <c>Id</c>) an exact <c>id</c> wins, else the first one that holds a string. Read through
    /// <see cref="JsonDocument"/>, which tolerates duplicate property names that a <see cref="JsonObject"/> rejects once
    /// it is enumerated; an entry that cannot be read this way has no known id and is simply retained.
    /// </summary>
    private static string? RawId(JsonNode node)
    {
        try
        {
            using var document = JsonDocument.Parse(node.ToJsonString());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var matches = document.RootElement.EnumerateObject()
                .Where(property => property.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string? Read(JsonProperty property) => property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            return matches.Where(property => property.Name == "id").Select(Read).FirstOrDefault(id => id is not null)
                   ?? matches.Select(Read).FirstOrDefault(id => id is not null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Moves a corrupt file aside. A failure here still leaves <see cref="Load"/> with an empty list.</summary>
    private void TryPreserveUnreadable()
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
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not save {Count} stored console(s) to {Path}")]
    private partial void LogSaveFailed(Exception exception, string path, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read {Path}; no stored consoles were loaded")]
    private partial void LogUnreadable(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not move the unreadable console file {Path} aside")]
    private partial void LogPreserveFailed(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored console {ConsoleId} was skipped: {Reason}")]
    private partial void LogSkipped(string consoleId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored console {ConsoleId} fails validation and stays unchanged in {Path}; fix or remove it by hand")]
    private partial void LogKeptRejected(string consoleId, string path);

    private sealed record Entry(string? Id, PS5Options? Options);
}
