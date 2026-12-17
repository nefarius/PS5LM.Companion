using System.Net;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Domain;

using Refit;

namespace PS5LM.Companion.Infrastructure.Http;

/// <summary>
/// Probes llama-server. Connection refusal is the expected answer before a model is loaded, so every
/// transport failure maps to <see cref="LlamaServerState.Closed"/> instead of an error.
/// </summary>
public sealed class LlamaServerProbe(ILlamaServerApi api, TimeProvider? time = null) : ILlamaServerProbe
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Verify proxy-reported readiness on the direct inference route before sending any request body.</summary>
    public static async Task<IPAddress?> VerifyDirectAsync(ConsoleDnsCache dns, Uri origin, string? model, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        using var client = new HttpClient(dns.CreatePooledHandler(handler =>
        {
            handler.UseProxy = false;
            handler.AllowAutoRedirect = false;
        })) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(3) };
        var direct = await new LlamaServerProbe(RestService.For<ILlamaServerApi>(client)).ProbeAsync(token);
        return direct.State == LlamaServerState.Serving && direct.LoadedModel == model
            && IPAddress.TryParse(direct.PeerAddress, out var address) ? address : null;
    }

    public async Task<LlamaProbeResult> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The counters are read at some point after the request is sent, so its start is a safe lower bound.
            var observedAt = _time.GetUtcNow();
            using var metrics = await api.GetMetricsAsync(cancellationToken);

            // Refit reports a transport failure (refused, unreachable) as a response without a status code.
            if (metrics.Error is not null and not ApiException || metrics.StatusCode is null)
            {
                // An aborted probe is not a closed server.
                cancellationToken.ThrowIfCancellationRequested();
                return LlamaProbeResult.Closed;
            }

            if (metrics.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new LlamaProbeResult(LlamaServerState.Loading, null, null);
            }

            if (!metrics.IsSuccessStatusCode)
            {
                // llama-server answers 404 (or 501) when metrics are not enabled: serving, without telemetry. Any other
                // status (401, 403, 500, ...) is something else on that port, or a server that is failing: not a model to use.
                return metrics.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented
                    ? await ServingAsync(metrics, null, null, cancellationToken)
                    : LlamaProbeResult.Closed;
            }

            // While the model loads the server can answer 200 without llama.cpp counters; that is not "ready" yet.
            if (metrics.Content?.Contains("tokens_predicted_total", StringComparison.Ordinal) != true)
            {
                return new LlamaProbeResult(LlamaServerState.Loading, null, null);
            }

            return await ServingAsync(metrics, metrics.Content, observedAt, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Refused, unreachable or timed out. Polly's TimeoutRejectedException does not derive from
            // OperationCanceledException, so it is caught here; a cancelled probe still propagates.
            return LlamaProbeResult.Closed;
        }
    }

    private async Task<LlamaProbeResult> ServingAsync(IApiResponse<string> metrics, string? text, DateTimeOffset? observedAt, CancellationToken cancellationToken)
    {
        var serving = new LlamaProbeResult(LlamaServerState.Serving, text, null, observedAt);
        try
        {
            using var models = await api.GetModelsAsync(cancellationToken);
            var ready = PeerOf(metrics.RequestMessage);
            var peer = PeerOf(models.RequestMessage);
            return serving with
            {
                LoadedModel = models.IsSuccessStatusCode ? models.Content?.Data?.FirstOrDefault()?.Id : null,
                PeerAddress = ready == peer ? peer : string.Empty,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return serving;
        }
    }

    private static string? PeerOf(HttpRequestMessage? request) =>
        request?.Options.TryGetValue(RetiringHandler.Peer, out var peer) == true ? peer : null;
}
