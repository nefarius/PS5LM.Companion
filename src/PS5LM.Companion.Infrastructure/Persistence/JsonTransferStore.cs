using System.Text.Json;
using System.Text.Json.Serialization;

using System.Globalization;

using Microsoft.Extensions.Logging;

using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.Infrastructure.Persistence;

/// <summary>Keeps transfers and console copies in a JSON file, replaced atomically so a crash never truncates it.</summary>
public sealed class JsonTransferStore(TransferOptions options, ILogger<JsonTransferStore>? logger = null) : ITransferStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>The newer state version that was found and must not be overwritten; 0 when there is none.</summary>
    private volatile int _refusedVersion;

    public async Task<TransferStoreState> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(options.StateFile))
        {
            return TransferStoreState.Empty;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var stream = File.OpenRead(options.StateFile);
            var first = FirstByte(stream);
            stream.Position = 0;
            if (first < 0)
            {
                return TransferStoreState.Empty;
            }

            if (first == '[')
            {
                var transfers = await JsonSerializer.DeserializeAsync<List<Transfer>>(stream, Json, cancellationToken) ?? [];
                return new TransferStoreState(1, transfers, [], []);
            }

            var state = await JsonSerializer.DeserializeAsync<TransferStoreState>(stream, Json, cancellationToken)
                        ?? TransferStoreState.Empty;
            if (state.Version > TransferStoreState.CurrentVersion)
            {
                _refusedVersion = state.Version;
                throw new InvalidDataException(
                    $"Transfer state version {state.Version} is newer than this companion supports ({TransferStoreState.CurrentVersion}).");
            }

            return new TransferStoreState(
                state.Version,
                state.Transfers ?? [],
                state.CopyBatches ?? [],
                state.CopyItems ?? []);
        }
        catch (JsonException ex)
        {
            // A corrupt state file must not stop the companion; the transfers are re-requestable. The file is kept
            // under another name for inspection, because the next save replaces it.
            logger?.LogWarning(ex, "Could not read the transfer state {Path}; starting empty", options.StateFile);
            PreserveUnreadable();
            return TransferStoreState.Empty;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(TransferStoreState state, CancellationToken cancellationToken)
    {
        if (_refusedVersion is var version and > 0)
        {
            throw new InvalidDataException(
                $"Transfer state version {version} was left untouched because this companion cannot read it.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(options.StateFile))!;
            Directory.CreateDirectory(directory);
            var envelope = state with { Version = TransferStoreState.CurrentVersion };
            await AtomicFile.WriteAsync(options.StateFile, stream => JsonSerializer.SerializeAsync(stream, envelope, Json, cancellationToken));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The first byte that is not white space, after an optional UTF-8 byte order mark.</summary>
    private static int FirstByte(Stream stream)
    {
        var bom = new byte[3];
        var read = stream.Read(bom, 0, 3);
        if (!(read == 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF))
        {
            stream.Position = 0;
        }

        int value;
        do
        {
            value = stream.ReadByte();
        }
        while (value is ' ' or '\n' or '\r' or '\t');

        return value;
    }

    private void PreserveUnreadable()
    {
        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            File.Move(options.StateFile, $"{options.StateFile}.{stamp}.{Guid.NewGuid():N}.unreadable");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not move the unreadable transfer state {Path} aside", options.StateFile);
        }
    }
}
