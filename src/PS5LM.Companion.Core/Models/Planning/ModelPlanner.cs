using System.Globalization;

namespace PS5LM.Companion.Core.Models.Planning;

/// <summary>
/// Whether a model fits, and the context and KV-cache type it would be given.
/// Based on <c>plan_model</c> in PS5LM's <c>ps5/app/model_plan.cpp</c>, including the v0.13.0 streaming fallback.
/// </summary>
/// <param name="Ctx">The context, in tokens. 0 when <see cref="Fits"/> is false.</param>
/// <param name="KvType"><c>f16</c>, <c>q8_0</c>, <c>q8_0/q4_0</c> or <c>q4_0</c>. Empty when <see cref="Fits"/> is false.</param>
/// <param name="Why">One line, in the same shape the app shows.</param>
/// <param name="MoeStream">True when the fit depends on streaming experts.</param>
/// <param name="MoeCacheMib">The estimated expert cache, in MiB, included in <see cref="TotalGib"/>.</param>
public sealed record ModelPlan(
    bool Fits,
    uint Ctx,
    string KvType,
    double TotalGib,
    double BudgetGib,
    string Why,
    uint Ubatch,
    double ReserveGib,
    bool MoeStream = false,
    uint MoeCacheMib = 0);

/// <summary>
/// Picks the longest context and the best KV-cache type that fit the free device memory.
/// The reserve and the KV formulas are the app's, including counting a hybrid model's recurrent
/// state twice (the live state and one prompt checkpoint).
/// </summary>
public static class ModelPlanner
{
    public const double GiB = 1073741824.0;

    /// <summary>The fixed reserve the app's model page uses before it has read a header.</summary>
    public const double WeightReserveGib = 1.0;

    /// <summary>llama-server's <c>-ub</c> for a language model. Decision models and image encoders use 2048.</summary>
    public const uint PromptUbatch = 64;

    private static readonly uint[] Contexts = [262144, 196608, 131072, 65536, 32768, 16384, 8192, 4096];

    private static readonly string[] KvTypes = ["f16", "q8_0", "q4_0"];

    private static readonly string[] AsymmetricKvTypes = ["f16", "q8_0", "q8_0/q4_0", "q4_0"];

    private static readonly double[] MoeCacheTargetsGib = [4.0, 1.5];

    /// <summary>Asymmetric K=<c>q8_0</c>, V=<c>q4_0</c>, as PS5LM 0.12.0 writes it.</summary>
    public const string AsymmetricKv = "q8_0/q4_0";

    /// <summary>Substring of the file name, model name or architecture, and that preset's context cap. 0 means no cap.</summary>
    private static readonly (string Match, uint MaxContext)[] Presets =
    [
        ("bonsai", 65536),
        ("qwen4", 0),
        ("qwen3.8", 0),
        ("qwen3.6", 0),
        ("qwen3.5", 0),
        ("ornith", 0),
        ("gemma", 0),
        ("gpt-oss", 16384),
        ("granite", 0),
        ("nemotron", 0),
        ("mistral", 0),
        ("llama", 0),
    ];

    /// <summary>True when the weights plus the page's 1 GiB reserve are already over the budget, so the header is not worth reading.</summary>
    public static bool WeightsAloneExceed(long bytes, double budgetGib) => (bytes / GiB) + WeightReserveGib > budgetGib;

    public static ModelPlan Plan(GgufModelInfo model, double budgetGib, uint ctxCap = 65536, string? kvType = null, uint ubatch = PromptUbatch, ulong projectorBytes = 0, bool allowAsymmetricKv = false, bool allowMoeStream = false)
    {
        var cap = PresetCap(model, ctxCap, allowMoeStream);
        if (!string.IsNullOrEmpty(model.Decision))
        {
            cap = Math.Min(cap, 4096);
        }

        if (model.TrainedContext > 0)
        {
            cap = Math.Min(cap, model.TrainedContext);
        }

        var wide = !string.IsNullOrEmpty(model.Decision) || projectorBytes > 0;
        var usedUbatch = wide ? 2048 : Math.Max(ubatch, 1);
        var stateGib = model.StateBytes / GiB;
        var ubExtra = !wide && usedUbatch > PromptUbatch
            ? (usedUbatch - PromptUbatch) * (double)model.FeedForwardLength * 38.0 / GiB
            : 0;
        var reserve = 0.75 + stateGib + (projectorBytes > 0 ? 0.25 : 0) + (wide ? 0.5 : 0) + ubExtra;
        var fileGib = model.FileBytes / GiB;
        var projectorGib = projectorBytes / GiB;
        var weights = fileGib + projectorGib;
        var forced = string.IsNullOrWhiteSpace(kvType) || kvType.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : kvType.Trim().ToLowerInvariant();
        var types = allowAsymmetricKv || string.Equals(forced, AsymmetricKv, StringComparison.Ordinal) ? AsymmetricKvTypes : KvTypes;

        ModelPlan Fit(uint ctx, string type, double total, uint moeCacheMib = 0)
        {
            var decision = string.IsNullOrEmpty(model.Decision) ? string.Empty : $"decision model ({model.Decision}), ";
            var images = projectorBytes > 0 ? ", images" : string.Empty;
            var streaming = moeCacheMib > 0 ? $", {moeCacheMib} MiB MoE stream" : string.Empty;
            var why = $"{decision}{ctx / 1024}k context, {type} cache{images}{streaming}: {OneDecimal(total)} of {OneDecimal(budgetGib)} GiB";
            return new ModelPlan(true, ctx, type, total, budgetGib, why, usedUbatch, reserve, moeCacheMib > 0, moeCacheMib);
        }

        if (TryFit(model, cap, forced, types, usedUbatch, weights, stateGib, reserve, budgetGib) is { } ordinary)
        {
            return Fit(ordinary.Ctx, ordinary.KvType, ordinary.TotalGib);
        }

        if (allowMoeStream && model.Ok && string.IsNullOrEmpty(model.Decision) && model.ExpertCount >= 8 && fileGib > budgetGib)
        {
            const double transientGib = 0.5;
            const uint cacheStepMib = 256;
            var rows = model.Architecture == "qwen4exp";
            var resident = (rows ? 1.6 : Math.Min(fileGib * 0.25, 2.5)) + projectorGib;
            foreach (var minCacheGib in MoeCacheTargetsGib)
            {
                if (TryFit(model, cap, forced, types, usedUbatch, resident, stateGib, reserve, budgetGib - minCacheGib - transientGib) is { } streamed)
                {
                    // Report resident memory and the expert cache, leaving at least 512 MiB outside the estimate.
                    var freeGib = budgetGib - streamed.TotalGib - transientGib;
                    var steps = (uint)Math.Min(Math.Floor(freeGib * 4), uint.MaxValue / cacheStepMib);
                    var moeCacheMib = steps * cacheStepMib;
                    return Fit(streamed.Ctx, streamed.KvType, streamed.TotalGib + (moeCacheMib / 1024.0), moeCacheMib);
                }
            }
        }

        // The smallest plan the loop tried: a 4k context on the smallest (or the forced) cache type.
        var bare = weights + KvGib(model, forced ?? types[^1], usedUbatch, 4096) + stateGib + reserve;
        return new ModelPlan(
            false,
            0,
            string.Empty,
            bare,
            budgetGib,
            $"needs {OneDecimal(bare)} GiB with a 4k context and its KV cache; {OneDecimal(budgetGib)} GiB is free",
            usedUbatch,
            reserve);
    }

    private static (uint Ctx, string KvType, double TotalGib)? TryFit(
        GgufModelInfo model, uint cap, string? forced, string[] types, uint ubatch, double weights, double stateGib, double reserve, double budget)
    {
        foreach (var ctx in Contexts)
        {
            if (ctx > cap)
            {
                continue;
            }

            foreach (var type in types)
            {
                if (forced is not null && !string.Equals(type, forced, StringComparison.Ordinal))
                {
                    continue;
                }

                // f16 only where it is cheap, unless the user forced it.
                if (forced is null && type == "f16" && ctx > 8192)
                {
                    continue;
                }

                var total = weights + KvGib(model, type, ubatch, ctx) + stateGib + reserve;
                if (total <= budget)
                {
                    return (ctx, type, total);
                }
            }
        }

        return null;
    }

    private static double KvGib(GgufModelInfo model, string type, uint ubatch, uint ctx) =>
        ((KvBytesPerToken(model, type) * ctx)
            + (model.SlidingWindowLayers * KvBytesPerLayerToken(model, type) * SwaTokens(model.SlidingWindow, ubatch, ctx))) / GiB;

    /// <summary>Sliding-window cache tokens: window plus batch rounded up to 256, capped at the context. Widened so huge headers cannot wrap.</summary>
    private static uint SwaTokens(uint window, uint ubatch, uint cap)
    {
        var rounded = (((ulong)window + ubatch + 255) / 256) * 256;
        return (uint)Math.Min(cap, rounded);
    }

    /// <summary>Bytes of KV cache per token of context for the full-attention layers. Sliding-window layers are separate.</summary>
    public static double KvBytesPerToken(GgufModelInfo model, string type)
    {
        var fullLayers = Math.Max(0L, (long)model.KeyValueLayers - model.SlidingWindowLayers);
        return fullLayers * KvBytesPerLayerToken(model, type);
    }

    private static double KvBytesPerLayerToken(GgufModelInfo model, string type)
    {
        if (type.Equals(AsymmetricKv, StringComparison.OrdinalIgnoreCase))
        {
            return model.KeyValueHeads * ((model.KeyLength * (34.0 / 32)) + (model.ValueLength * (18.0 / 32)));
        }

        var perElement = type.Equals("f16", StringComparison.OrdinalIgnoreCase) ? 2.0
            : type.Equals("q8_0", StringComparison.OrdinalIgnoreCase) ? 34.0 / 32
            : 18.0 / 32;
        return model.KeyValueHeads * ((double)model.KeyLength + model.ValueLength) * perElement;
    }

    private static uint PresetCap(GgufModelInfo model, uint ctxCap, bool allowMoeStream)
    {
        if (!string.IsNullOrEmpty(model.Decision))
        {
            return ctxCap;
        }

        var haystack = $"{model.FileName} {model.Name} {model.Architecture}".ToLowerInvariant();
        foreach (var (match, maxContext) in Presets)
        {
            if ((match == "qwen4" && !allowMoeStream) || !haystack.Contains(match, StringComparison.Ordinal))
            {
                continue;
            }

            return maxContext > 0 ? Math.Min(ctxCap, maxContext) : ctxCap;
        }

        return ctxCap;
    }

    private static string OneDecimal(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
