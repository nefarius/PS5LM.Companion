using System.Text;
using System.Text.Json;

using Polly.Timeout;

using PS5LM.Companion.Core.Abstractions;

namespace PS5LM.Companion.Infrastructure.Http;

/// <summary>
/// REST API of the required nefarius VoidShell fork (port 7007 by default): <c>/api/stats</c> (version, <c>semver</c>,
/// <c>running_app</c> and <c>firmware</c>), <c>/api/library</c>, <c>/api/version</c> when stats omits both version fields,
/// and <c>POST /api/launch</c> with the title ID as plain text. Releases from <c>v1.1.1-nefarius.4</c> also serve
/// <c>GET /api/processes</c> and <c>POST /api/kill</c> (pid as plain text), used to stop a stuck Payload Manager.
/// The JSON <c>version</c> field is frozen at <c>V1.1</c> and deprecated; <c>semver</c> is the canonical release
/// (absent on upstream and older fork builds). A probe accepts the port when either field is a non-empty string.
/// Upstream-shaped stats are still accepted. Transport failures are an unavailable snapshot.
/// </summary>
public sealed class VoidShellClient(
    HttpClient http,
    HttpClient? launchHttp = null,
    TimeProvider? time = null,
    int libraryCacheSeconds = 0) : IAppControlProvider, IProcessControl
{
    public const int LaunchWaitTimeoutMs = 10_000;
    public static readonly TimeSpan LaunchHttpTimeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _libraryGate = new();
    private LibraryCache? _library;
    private int _libraryGeneration;

    public AppProviderKind Kind => AppProviderKind.VoidShell;

    public void InvalidateCache()
    {
        lock (_libraryGate)
        {
            _libraryGeneration++;
            _library = null;
        }
    }

    public async Task<AppProviderSnapshot> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The nefarius fork already reports version and semver on /api/stats. Querying stats first
            // lets a poll skip /api/version when those fields are present. Connection: close on VoidShell
            // means each skipped request is one fewer short-lived TCP session.
            using var stats = await GetJsonAsync("api/stats", cancellationToken);
            var version = stats is null ? null : ReadNonEmptyString(stats.RootElement, "version");
            var semVer = stats is null ? null : ReadNonEmptyString(stats.RootElement, "semver");
            if (version is null && semVer is null)
            {
                using var versionDoc = await GetJsonAsync("api/version", cancellationToken);
                if (versionDoc is null)
                {
                    return AppProviderSnapshot.Unavailable(Kind, "Port answered but is not VoidShell.");
                }

                version = ReadNonEmptyString(versionDoc.RootElement, "version");
                semVer = ReadNonEmptyString(versionDoc.RootElement, "semver");
                if (version is null && semVer is null)
                {
                    return AppProviderSnapshot.Unavailable(Kind, "Port answered but is not VoidShell.");
                }
            }

            var installed = await ReadLibraryAsync(cancellationToken);
            if (installed is null)
            {
                return AppProviderSnapshot.Unavailable(Kind, "VoidShell's library could not be read.");
            }

            var runningKnown = false;
            string? firmware = null;
            string? active = null;
            if (stats is not null)
            {
                runningKnown = true;
                if (stats.RootElement.TryGetProperty("firmware", out var firmwareElement) && firmwareElement.ValueKind == JsonValueKind.String
                    && firmwareElement.GetString() is { Length: > 0 } text)
                {
                    firmware = text.Trim();
                }

                var state = stats.RootElement.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                    ? stateElement.GetString()
                    : null;
                if (stats.RootElement.TryGetProperty("running_app", out var running) && running.ValueKind == JsonValueKind.String)
                {
                    // The fork reports the running big app regardless of focus; empty means nothing runs.
                    active = running.GetString();
                }
                else if (stats.RootElement.TryGetProperty("active_game", out var game) && game.ValueKind == JsonValueKind.String
                    && (state is null || string.Equals(state, "GAME", StringComparison.OrdinalIgnoreCase)))
                {
                    // Upstream: active_game keeps the last title after it exits and follows focus, so only
                    // state GAME counts (MENU is the system UI). Without a state field, trust the title.
                    active = game.GetString();
                }
            }

            return new AppProviderSnapshot(Kind, true, version, installed, runningKnown, active, null, firmware, semVer);
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            return AppProviderSnapshot.Unavailable(Kind, ex.Message);
        }
    }

    private async Task<IReadOnlyList<string>?> ReadLibraryAsync(CancellationToken cancellationToken)
    {
        var cache = TimeSpan.FromSeconds(libraryCacheSeconds);
        int generation;
        lock (_libraryGate)
        {
            generation = _libraryGeneration;
            if (_library is { } cached && cache > TimeSpan.Zero && cached.Generation == generation)
            {
                var age = _time.GetElapsedTime(cached.FetchedAt);
                if (age >= TimeSpan.Zero && age < cache)
                {
                    return cached.Titles;
                }
            }
        }

        using var library = await GetJsonAsync("api/library", cancellationToken);
        if (library is null
            || !library.RootElement.TryGetProperty("games", out var games)
            || games.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var installed = new List<string>();
        foreach (var game in games.EnumerateArray())
        {
            if (game.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var exists = !game.TryGetProperty("exists", out var existsElement) || existsElement.ValueKind != JsonValueKind.False;
            if (exists && game.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } value)
            {
                installed.Add(value);
            }
        }

        if (cache > TimeSpan.Zero)
        {
            lock (_libraryGate)
            {
                if (_libraryGeneration == generation)
                {
                    _library = new LibraryCache(installed, _time.GetTimestamp(), generation);
                }
            }
        }

        return installed;
    }

    private sealed record LibraryCache(IReadOnlyList<string> Titles, long FetchedAt, int Generation);

    public async Task<AppLaunchResult> LaunchAsync(string titleId, CancellationToken cancellationToken)
    {
        try
        {
            // Older builds ignore the query and queue the title. Never send a second POST.
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/launch?wait=1&timeout_ms={LaunchWaitTimeoutMs}")
            {
                Content = new StringContent(titleId, Encoding.UTF8, "text/plain"),
            };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(LaunchHttpTimeout);
            using var response = await (launchHttp ?? http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            try
            {
                await response.Content.LoadIntoBufferAsync(64 * 1024, deadline.Token);
                using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
                InvalidateCache();
                return LaunchReply((int)response.StatusCode, body.RootElement, titleId);
            }
            catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
            {
                InvalidateCache();
                return LaunchReply((int)response.StatusCode, default, titleId);
            }
        }
        catch (Exception ex) when (ex is TimeoutRejectedException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            InvalidateCache();
            return new AppLaunchResult(true, false, "Timed out waiting for VoidShell. The app may still start.");
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            InvalidateCache();
            return new AppLaunchResult(false, false, ex.Message);
        }
    }

    private static AppLaunchResult LaunchReply(int httpStatus, JsonElement body, string titleId)
    {
        string? Text(string key) => body.ValueKind == JsonValueKind.Object ? ReadNonEmptyString(body, key) : null;
        var status = Text("status");
        var running = Text("running_app");
        if (httpStatus == 504 || status == "timeout")
        {
            var detail = running is null ? string.Empty : $" Running title: {running}.";
            return new(true, false, $"Launch sent, but VoidShell timed out waiting for the app to start.{detail}");
        }

        if (httpStatus == 200 && status == "ok")
        {
            if (!body.TryGetProperty("confirmed", out var confirmed))
            {
                return new(true, true, "VoidShell queued the title; it does not confirm the launch succeeded.");
            }

            if (confirmed.ValueKind == JsonValueKind.True
                && body.TryGetProperty("already_running", out var already)
                && already.ValueKind is JsonValueKind.True or JsonValueKind.False
                && (!body.TryGetProperty("title_id", out _) || string.Equals(Text("title_id"), titleId, StringComparison.OrdinalIgnoreCase))
                && (!body.TryGetProperty("running_app", out _) || string.Equals(running, titleId, StringComparison.OrdinalIgnoreCase)))
            {
                return new(true, true, already.GetBoolean() ? "Already running." : "Launch confirmed.", Confirmed: true, AlreadyRunning: already.GetBoolean());
            }
        }

        var error = Text("error") ?? (httpStatus == 200 ? "Invalid launch response." : $"HTTP {httpStatus}.");
        if (Text("code") is { } code && code != "0x00000000")
        {
            error += $" ({code})";
        }

        return new(true, false, error, Conflict: httpStatus == 409);
    }

    /// <summary><c>GET /api/processes</c>; <see langword="null"/> when the answer is missing, which is how an older fork looks (404).</summary>
    public async Task<IReadOnlyList<RemoteProcess>?> ListAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync("api/processes", cancellationToken);
            if (document is null
                || !document.RootElement.TryGetProperty("processes", out var processes)
                || processes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new List<RemoteProcess>();
            foreach (var process in processes.EnumerateArray())
            {
                if (process.ValueKind == JsonValueKind.Object
                    && process.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var id)
                    && process.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    result.Add(new RemoteProcess(id, name.GetString() ?? string.Empty));
                }
            }

            return result;
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            return null;
        }
    }

    /// <summary><c>POST /api/kill</c> with the pid as plain text; true only for <c>{"status":"ok"}</c>.</summary>
    public async Task<bool> KillAsync(int pid, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new StringContent(pid.ToString(System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8, "text/plain");
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/kill") { Content = content };
            // The fork refuses a kill without this header, which keeps a web page from sending one cross-origin.
            request.Headers.Add("X-VoidShell-Request", "1");
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "ok";
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken) || ex is JsonException)
        {
            return false;
        }
    }

    private static string? ReadNonEmptyString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = element.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(path, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        try
        {
            var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Connection failures and probe timeouts. <see cref="TimeoutRejectedException"/> does not derive from
    /// <see cref="OperationCanceledException"/>, so it has to be named. A cancelled call still propagates:
    /// Polly only raises the timeout when the caller's token was not already cancelled.
    /// </summary>
    internal static bool IsTransient(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && ex is HttpRequestException or IOException or TimeoutRejectedException or OperationCanceledException;
}
