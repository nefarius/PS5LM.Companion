using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.Tests.Support;

internal static class ProvisioningFixtures
{
    /// <summary>A provisioning service for a page that only reads it. Starting a job would fail.</summary>
    public static ConsoleProvisioningService Idle(IConsoleRegistry registry, TransferService transfers) =>
        new(registry, new UnusedSessions(), transfers, TimeProvider.System);

    private sealed class UnusedSessions : ISetupSessionFactory
    {
        public SetupSession Create(PS5Options options, ISetupUi ui) => throw new NotSupportedException();
    }
}

/// <summary>Hands a <see cref="SetupHarness"/> console to the provisioning service, wired to the job's own UI.</summary>
internal sealed class HarnessSessions(SetupHarness harness) : ISetupSessionFactory
{
    public int Created { get; private set; }

    public SetupSession Create(PS5Options options, ISetupUi ui)
    {
        Created++;
        return new SetupSession(harness.Services with { Ui = ui });
    }
}
