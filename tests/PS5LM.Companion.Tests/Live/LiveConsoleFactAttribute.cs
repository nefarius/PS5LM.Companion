namespace PS5LM.Companion.Tests.Live;

/// <summary>
/// Marks an opt-in smoke test that talks to a real jailbroken PS5 on the LAN.
/// Skipped in normal runs and CI unless <c>PS5_LIVE_HOST</c> is set; tests marked
/// <see cref="Mutating"/> also require <c>PS5_LIVE_ALLOW_MUTATIONS=1</c>.
/// </summary>
public sealed class LiveConsoleFactAttribute : FactAttribute
{
    public const string HostEnvVar = "PS5_LIVE_HOST";
    public const string AllowMutationsEnvVar = "PS5_LIVE_ALLOW_MUTATIONS";

    public LiveConsoleFactAttribute(bool mutating = false)
    {
        Mutating = mutating;

        var host = Environment.GetEnvironmentVariable(HostEnvVar);
        if (string.IsNullOrWhiteSpace(host))
        {
            Skip = $"Set {HostEnvVar} to run live-console smoke tests.";
            return;
        }

        if (mutating && !string.Equals(Environment.GetEnvironmentVariable(AllowMutationsEnvVar), "1", StringComparison.Ordinal))
        {
            Skip = $"Set {AllowMutationsEnvVar}=1 to run mutating live-console tests against {host}.";
        }
    }

    public bool Mutating { get; }
}
