using System.Net;

namespace PS5LM.Companion.Core.Abstractions;

/// <summary>In-memory credentials for one runtime, usable only at the literal peer that supplied them.</summary>
public interface ILlamaApiKeySource
{
    string? Get(IPAddress peer);

    /// <summary>Call only after a direct, non-redirected response from this peer rejected the supplied key (or no key).</summary>
    Task<string?> RefreshAfterUnauthorizedAsync(IPAddress peer, string? rejectedKey, CancellationToken cancellationToken);
}
