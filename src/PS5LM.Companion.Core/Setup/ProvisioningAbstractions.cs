using PS5LM.Companion.Core.Discovery;

namespace PS5LM.Companion.Core.Setup;

/// <summary>The clients for one setup or update run. Disposing it closes the FTP connection.</summary>
public sealed class SetupSession(SetupServices services, IDisposable? owned = null) : IDisposable
{
    public SetupServices Services { get; } = services;

    public void Dispose() => owned?.Dispose();
}

/// <summary>Builds the long-timeout clients a setup or update run needs, reporting progress to <paramref name="ui"/>.</summary>
public interface ISetupSessionFactory
{
    SetupSession Create(PS5Options options, ISetupUi ui);
}
