using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using Polly.Timeout;

using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;

namespace PS5LM.Companion.Infrastructure.Setup;

/// <summary>
/// Payload Manager administration over plain <see cref="HttpClient"/>. It speaks the forms that 0.5.x and 0.6.x share
/// (<c>/version</c>, <c>/list_payloads</c>, <c>/manage:upload</c>, <c>/loadpayload:</c>, <c>/shutdown</c>), the 0.6.x
/// config calls, and <c>/autoload_status</c>. Every mutating request carries <c>X-PLDMGR-Request: 1</c>, which 0.6.x requires and 0.5.x ignores.
/// </summary>
public sealed class PayloadManagerAdminClient(HttpClient http, ILogger<PayloadManagerAdminClient>? logger = null) : IPayloadManagerAdmin
{
    private const string Marker = "X-PLDMGR-Request";

    private string BaseAddressForLog => DescribeBaseAddress(http.BaseAddress);

    /// <summary>Scheme, host, port, and path only — excludes URI user-info from diagnostics.</summary>
    private static string DescribeBaseAddress(Uri? address)
    {
        if (address is null)
        {
            return "(none)";
        }

        var port = address.IsDefaultPort ? string.Empty : $":{address.Port}";
        return $"{address.Scheme}://{address.Host}{port}{address.AbsolutePath}";
    }

    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("version", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogDebug("Payload Manager {BaseAddress} /version returned HTTP {StatusCode}", BaseAddressForLog, (int)response.StatusCode);
                return null;
            }

            var text = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            return PayloadManagerVersion.NormalizedPrefix(text);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger?.LogDebug(ex, "Payload Manager {BaseAddress} /version probe did not answer", BaseAddressForLog);
            return null;
        }
    }

    /// <summary>
    /// A manager that did not answer: refused, dropped, or past the client's timeout (Polly's <see cref="TimeoutRejectedException"/>
    /// is not an <see cref="OperationCanceledException"/>). The caller's own cancellation is never one of these.
    /// </summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken cancellationToken, bool includeJson = false) =>
        !cancellationToken.IsCancellationRequested
        && (ex is HttpRequestException or TaskCanceledException or TimeoutRejectedException || (includeJson && ex is JsonException));

    public async Task<IReadOnlyList<ManagedPayload>> ListPayloadsAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("list_payloads", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = Snippet(await response.Content.ReadAsStringAsync(cancellationToken));
            logger?.LogWarning("Payload Manager {BaseAddress} /list_payloads failed with HTTP {StatusCode}: {Body}", BaseAddressForLog, (int)response.StatusCode, body);
        }

        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var result = new List<ManagedPayload>();
        var root = document.RootElement;
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var slot = Text(item, "slot");
                var path = Text(item, "path");
                var fileName = Text(item, "filename") ?? (path is null ? null : path[(path.LastIndexOf('/') + 1)..]);
                if (!string.IsNullOrEmpty(slot) && !string.IsNullOrEmpty(fileName))
                {
                    result.Add(new ManagedPayload(slot, Text(item, "id"), fileName, path));
                }
            }
        }
        else if (root.TryGetProperty("payloads", out var paths) && paths.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in paths.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String))
            {
                var path = entry.GetString()!;
                result.Add(new ManagedPayload(string.Empty, null, path[(path.LastIndexOf('/') + 1)..], path));
            }
        }

        return result;
    }

    public Task UploadAsync(string fileName, Stream content, CancellationToken cancellationToken) =>
        UploadAsync(fileName, content, replace: false, cancellationToken);

    public async Task UploadAsync(string fileName, Stream content, bool replace, CancellationToken cancellationToken)
    {
        // Payload Manager 0.6.x defaults mode to "new" and rejects existing slots with HTTP 500; callers that
        // intend to overwrite pass replace=true ("mode=replace"), which 0.5.x ignores.
        var query = "./manage:upload?filename=" + Uri.EscapeDataString(fileName) + (replace ? "&mode=replace" : string.Empty);
        using var request = new HttpRequestMessage(HttpMethod.Post, query);
        request.Headers.Add(Marker, "1");
        request.Content = new StreamContent(content);
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = Snippet(await response.Content.ReadAsStringAsync(cancellationToken));
            logger?.LogWarning(
                "Payload Manager {BaseAddress} refused upload of {FileName} with HTTP {StatusCode}: {Body}",
                BaseAddressForLog,
                fileName,
                (int)response.StatusCode,
                body);
            throw new IOException($"Payload Manager refused the upload of {fileName} ({(int)response.StatusCode}){(body.Length == 0 ? string.Empty : ": " + body)}.");
        }
    }

    public async Task<PayloadLaunchResult> LoadAsync(string target, CancellationToken cancellationToken)
    {
        // Same shape as the manager's own page (encodeURI): slashes stay, everything else is escaped.
        var encoded = string.Join('/', target.Split('/').Select(Uri.EscapeDataString));
        try
        {
            // 0.6.x only accepts POST for anything that changes state; 0.5.x launched on GET.
            var response = await SendLoadAsync(HttpMethod.Post, encoded, cancellationToken);
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                response.Dispose();
                response = await SendLoadAsync(HttpMethod.Get, encoded, cancellationToken);
            }

            using var _ = response;
            var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning(
                    "Payload Manager {BaseAddress} failed to launch {Target} with HTTP {StatusCode}: {Body}",
                    BaseAddressForLog,
                    target,
                    (int)response.StatusCode,
                    Snippet(body));
            }

            return response.IsSuccessStatusCode
                ? new PayloadLaunchResult(true, (int)response.StatusCode, string.IsNullOrEmpty(body) ? "OK" : body)
                : new PayloadLaunchResult(false, (int)response.StatusCode, string.IsNullOrEmpty(body) ? $"Payload Manager returned {(int)response.StatusCode}." : body);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} did not answer while launching {Target}", BaseAddressForLog, target);
            return new PayloadLaunchResult(false, null, $"Payload Manager did not answer: {ex.Message}");
        }
    }

    private async Task<HttpResponseMessage> SendLoadAsync(HttpMethod method, string encoded, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, "./loadpayload:" + encoded);
        request.Headers.Add(Marker, "1");
        return await http.SendAsync(request, cancellationToken);
    }

    public async Task<IReadOnlySet<string>?> GetProcessesAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("processes_list", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Payload Manager {BaseAddress} /processes_list returned HTTP {StatusCode}", BaseAddressForLog, (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("processes", out var processes) || processes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return processes.EnumerateArray()
                .Select(p => Text(p, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken, includeJson: true))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} /processes_list request failed", BaseAddressForLog);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<int, string>?> GetProcessIdsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("processes_list", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Payload Manager {BaseAddress} /processes_list returned HTTP {StatusCode}", BaseAddressForLog, (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("processes", out var processes) || processes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new Dictionary<int, string>();
            foreach (var process in processes.EnumerateArray())
            {
                if (process.ValueKind == JsonValueKind.Object
                    && process.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var id)
                    && Text(process, "name") is { Length: > 0 } name)
                {
                    result[id] = name;
                }
            }

            return result;
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken, includeJson: true))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} /processes_list request failed", BaseAddressForLog);
            return null;
        }
    }

    public async Task<bool> KillProcessAsync(int pid, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "process_kill?pid=" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(Marker, "1");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Payload Manager {BaseAddress} /process_kill?pid={Pid} returned HTTP {StatusCode}", BaseAddressForLog, pid, (int)response.StatusCode);
            }

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} /process_kill?pid={Pid} request failed", BaseAddressForLog, pid);
            return false;
        }
    }

    public async Task<AutoloadConfig?> GetAutoloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("get_config", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Payload Manager {BaseAddress} /get_config returned HTTP {StatusCode}", BaseAddressForLog, (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var enabled = root.TryGetProperty("AUTOLOAD_ENABLED", out var flag)
                && (flag.ValueKind == JsonValueKind.True || (flag.ValueKind == JsonValueKind.String && flag.GetString() == "true"));
            var delayReported = TryDelay(root, out var delay);
            return new AutoloadConfig(enabled, Text(root, "AUTOLOAD_LIST") ?? string.Empty, delay, delayReported);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken, includeJson: true))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} /get_config request failed", BaseAddressForLog);
            return null;
        }
    }

    public async Task<AutoloadRun?> GetAutoloadRunAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync("autoload_status", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogDebug("Payload Manager {BaseAddress} /autoload_status returned HTTP {StatusCode}", BaseAddressForLog, (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var state = Text(root, "state");
            if (string.IsNullOrWhiteSpace(state))
            {
                state = null;
            }
            var seconds = 0;
            var countdownKnown = root.TryGetProperty("remaining", out var remaining) && TryDelayValue(remaining, out seconds);
            var knownState = AutoloadRun.IsKnownState(state);
            return new AutoloadRun(state, countdownKnown ? seconds : 0, Text(root, "current"), Number(root, "done"), Number(root, "total"))
            {
                Understood = knownState || (string.IsNullOrWhiteSpace(state) && countdownKnown),
            };
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken, includeJson: true))
        {
            logger?.LogDebug(ex, "Payload Manager {BaseAddress} /autoload_status request failed", BaseAddressForLog);
            return null;
        }
    }

    public async Task SetAutoloadAsync(bool enabled, string list, int delaySeconds, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "set_config")
        {
            Content = JsonContent.Create(new Dictionary<string, object>
            {
                ["AUTOLOAD_ENABLED"] = enabled,
                ["AUTOLOAD_LIST"] = list,
                ["AUTOLOAD_DELAY"] = delaySeconds,
            }),
        };
        request.Headers.Add(Marker, "1");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = Snippet(await response.Content.ReadAsStringAsync(cancellationToken));
            logger?.LogWarning(
                "Payload Manager {BaseAddress} refused autoload settings (/set_config) with HTTP {StatusCode}: {Body}",
                BaseAddressForLog,
                (int)response.StatusCode,
                body);
            throw new IOException($"Payload Manager refused the autoload settings ({(int)response.StatusCode}){(body.Length == 0 ? string.Empty : ": " + body)}.");
        }
    }

    public async Task<bool> AbortAutoloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendAbortAsync(HttpMethod.Post, cancellationToken);
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                response.Dispose();
                response = await SendAbortAsync(HttpMethod.Get, cancellationToken);
            }

            using var _ = response;
            if (!response.IsSuccessStatusCode)
            {
                var body = Snippet(await response.Content.ReadAsStringAsync(cancellationToken));
                logger?.LogWarning(
                    "Payload Manager {BaseAddress} refused /abort with HTTP {StatusCode}: {Body}",
                    BaseAddressForLog,
                    (int)response.StatusCode,
                    body);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger?.LogWarning(ex, "Payload Manager {BaseAddress} /abort request failed", BaseAddressForLog);
            return false;
        }
    }

    private async Task<HttpResponseMessage> SendAbortAsync(HttpMethod method, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, "abort");
        request.Headers.Add(Marker, "1");
        return await http.SendAsync(request, cancellationToken);
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "shutdown");
        request.Headers.Add(Marker, "1");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is not HttpStatusCode.OK and not HttpStatusCode.NoContent && !response.IsSuccessStatusCode)
            {
                var body = Snippet(await response.Content.ReadAsStringAsync(cancellationToken));
                logger?.LogWarning(
                    "Payload Manager {BaseAddress} refused /shutdown with HTTP {StatusCode}: {Body}",
                    BaseAddressForLog,
                    (int)response.StatusCode,
                    body);
                throw new IOException($"Payload Manager refused to shut down ({(int)response.StatusCode}).");
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            // The manager can drop the connection while it exits, and a stuck one trips the client's timeout
            // (Polly's TimeoutRejectedException). The caller waits for the port to close either way.
            logger?.LogDebug(ex, "Payload Manager {BaseAddress} /shutdown connection ended before response", BaseAddressForLog);
        }
    }

    private static string Snippet(string body)
    {
        var trimmed = body.Trim();
        return trimmed.Length <= 300 ? trimmed : trimmed[..300];
    }

    /// <summary>0 through 3600, the range Payload Manager stores. Anything else counts as unreported.</summary>
    private static bool TryDelay(JsonElement root, out int delay)
    {
        delay = 0;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("AUTOLOAD_DELAY", out var value))
        {
            return false;
        }

        if (!TryDelayValue(value, out delay) || delay is < 0 or > 3600)
        {
            delay = 0;
            return false;
        }

        return true;
    }

    private static bool TryDelayValue(JsonElement value, out int delay)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetInt32(out delay);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return int.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out delay);
        }

        delay = 0;
        return false;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && TryDelayValue(value, out var number)
            ? number
            : 0;
}
