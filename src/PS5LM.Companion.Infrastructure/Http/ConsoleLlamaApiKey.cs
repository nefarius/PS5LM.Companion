using System.Net;
using System.Text;
using System.Text.Json;

using PS5LM.Companion.Core.Abstractions;

namespace PS5LM.Companion.Infrastructure.Http;

/// <summary>Coalesces credential discovery for a console. No file or key contents are logged or persisted.</summary>
internal sealed class ConsoleLlamaApiKey(Func<IPAddress, CancellationToken, Task<string?>> read, TimeProvider time) : ILlamaApiKeySource
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Snapshot? _current;

    public string? Get(IPAddress peer) => ForPeer(peer)?.Key;

    public async Task<string?> RefreshAfterUnauthorizedAsync(IPAddress peer, string? rejectedKey, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var previous = ForPeer(peer);
            if (previous?.Key is { } current && current != rejectedKey)
            {
                // Another caller already supplied a newer key, or this caller tried without one.
                return current;
            }

            if (previous is { Key: null } && time.GetElapsedTime(previous.Refreshed) < Cooldown)
            {
                return null;
            }

            // Stop handing out a rejected key while FTP is in flight.
            Volatile.Write(ref _current, null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReadBudget);
            string? found;
            try
            {
                found = await read(peer, timeout.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // FTP replies and parser diagnostics are not safe to disclose.
                found = null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var usable = found == rejectedKey ? null : found;
            Volatile.Write(ref _current, new Snapshot(peer, usable, time.GetTimestamp()));
            return usable;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static string? ReadSettings(string? text)
    {
        if (text is null)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(text.TrimStart('\uFEFF'));
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("api_key", out var key)
                && key.ValueKind == JsonValueKind.String)
            {
                // PS5LM strips these characters when loading settings.json.
                var builder = new StringBuilder();
                foreach (var character in key.GetString()!)
                {
                    if (IsKeyCharacter(character))
                    {
                        builder.Append(character);
                    }
                }

                return builder.Length == 0 ? null : builder.ToString();
            }
        }
        catch (JsonException)
        {
            // An unreadable settings file may still have a usable env.txt fallback.
        }

        return null;
    }

    internal static string? ReadEnvironment(string? text)
    {
        if (text is null)
        {
            return null;
        }

        const string prefix = "LLAMA_API_KEY=";
        string? found = null;
        using var lines = new StringReader(text.TrimStart('\uFEFF'));
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                // The last assignment wins; the first comma-separated entry is the app's preferred key.
                var value = line[prefix.Length..];
                var comma = value.IndexOf(',');
                var first = comma < 0 ? value : value[..comma];
                found = first.Length > 0 && first.All(IsKeyCharacter) ? first : null;
            }
        }

        return found;
    }

    private Snapshot? ForPeer(IPAddress peer)
    {
        var current = Volatile.Read(ref _current);
        return current is not null && current.Peer.Equals(peer) ? current : null;
    }

    private static bool IsKeyCharacter(char value) => value is > ' ' and <= '~' and not ',' and not '"';

    // Not a record: its generated ToString would include the secret.
    private sealed class Snapshot(IPAddress peer, string? key, long refreshed)
    {
        public IPAddress Peer { get; } = peer;
        public string? Key { get; } = key;
        public long Refreshed { get; } = refreshed;
    }
}
