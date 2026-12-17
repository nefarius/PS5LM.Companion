using System.ComponentModel.DataAnnotations;

using PS5LM.Companion.Core.Discovery;

namespace PS5LM.Companion.Core.Consoles;

/// <summary>
/// The consoles bound from the <c>PS5</c> configuration section: <c>PS5:Consoles:{id}:Host</c> and the other
/// <see cref="PS5Options"/> keys. These consoles cannot be edited. An empty list is valid; consoles can be added later.
/// </summary>
public sealed class ConsolesOptions
{
    public const string SectionName = "PS5";

    /// <summary>
    /// How long a console host lookup is reused, in seconds. 0 resolves on every connection. Lookups ask for IPv4
    /// and try IPv6 only when the name has no IPv4 address.
    /// </summary>
    [Range(0, 86_400)]
    public int DnsCacheSeconds { get; set; } = 300;

    /// <summary>Console settings keyed by a stable slug (lowercase letters, digits and hyphens).</summary>
    public Dictionary<string, PS5Options> Consoles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
