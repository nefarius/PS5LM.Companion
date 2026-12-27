using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Core.Updates;

namespace PS5LM.Companion.Core.Consoles;

/// <summary>
/// One managed console and all state that belongs to it: status, load tracking, model control and payload
/// launches. Nothing here is shared with another console, so a slow or dead console cannot affect the others.
/// </summary>
public sealed class ConsoleRuntime : IDisposable
{
    public ConsoleRuntime(string id, PS5Options options, ConsoleConnectors connectors, TimeProvider time, ConsoleSource source)
    {
        Id = id;
        Options = options;
        Source = source;
        Name = string.IsNullOrWhiteSpace(options.DisplayName) ? id : options.DisplayName.Trim();
        Description = Text(options.Description);
        Location = Text(options.Location);
        FileSystem = connectors.FileSystem;
        LlamaApiKey = connectors.LlamaApiKey;
        Store = new CompanionStatusStore();
        CommandGate = new ConsoleCommandGate();
        LoadTracker = new LoadTracker(time);
        Updates = connectors.UpdateCheck is { } check && connectors.Manifest is { } manifest
            ? new ComponentUpdateService(manifest, options, check, Store, time)
            : null;
        Status = new CompanionStatusService(
            options,
            connectors.FileSystem,
            connectors.Llama,
            connectors.Sensors,
            connectors.Payloads,
            connectors.Elfldr,
            LoadTracker,
            time,
            connectors.AppControl,
            connectors.Manifest,
            Updates);
        Models = new ModelCatalog(connectors.FileSystem);
        Control = new ModelControlService(connectors.FileSystem, Models, Status, Store, LoadTracker, TimeSpan.FromSeconds(options.LoadGraceSeconds), CommandGate);
        AutoLoad = new AutoLoadSettingsService(connectors.FileSystem, Models, Status, Store);
        Dependencies = new DependencyLaunchService(
            options,
            connectors.Payloads,
            connectors.Launcher,
            connectors.Elfldr,
            Status,
            Store,
            connectors.Manifest,
            connectors.UpdateCheck);
        ManagerRestart = new PayloadManagerRestartService(options, connectors.Recovery, connectors.Elfldr, Status, Store, time);
        Closer = new AppCloseService(connectors.FileSystem, Status, Store, LoadTracker, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1), CommandGate, time);
        Apps = new AppLaunchService(connectors.AppControl ?? [], Status, Store, connectors.Peer);
    }

    /// <summary>Shared by model control and the close service, which write the same command files.</summary>
    public ConsoleCommandGate CommandGate { get; }

    /// <summary>The stable slug used in URLs, persisted transfers and logs.</summary>
    public string Id { get; }

    /// <summary>Whether this console came from configuration or was added in the companion.</summary>
    public ConsoleSource Source { get; }

    /// <summary>The text shown to users.</summary>
    public string Name { get; }

    /// <summary>Optional purpose shown under <see cref="Name"/> in the navigation menu. Blank text is omitted.</summary>
    public string? Description { get; }

    /// <summary>Optional place shown on this console's status page. Blank text is omitted.</summary>
    public string? Location { get; }

    public string Host => Options.Host;

    public PS5Options Options { get; }

    public IPS5FileSystem FileSystem { get; }

    public ILlamaApiKeySource? LlamaApiKey { get; }

    public CompanionStatusStore Store { get; }

    public LoadTracker LoadTracker { get; }

    public CompanionStatusService Status { get; }

    /// <summary>Hash comparison against the pinned manifest, or null when the manifest could not be loaded.</summary>
    public ComponentUpdateService? Updates { get; }

    public ModelCatalog Models { get; }

    public ModelControlService Control { get; }

    /// <summary>Reads and writes the app's auto-load setting in <c>settings.json</c>.</summary>
    public AutoLoadSettingsService AutoLoad { get; }

    public DependencyLaunchService Dependencies { get; }

    public PayloadManagerRestartService ManagerRestart { get; }

    public AppLaunchService Apps { get; }

    public AppCloseService Closer { get; }

    private ConsoleRuntime? _predecessor;

    /// <summary>
    /// The runtime this one replaced, until the registry has announced the replacement to its subscribers. A subscriber
    /// that accounts per runtime can carry state over before the notice arrives, because the replacement is already
    /// visible through the registry by then.
    /// </summary>
    internal ConsoleRuntime? Predecessor
    {
        get => Volatile.Read(ref _predecessor);
        set => Volatile.Write(ref _predecessor, value);
    }

    public void Dispose() => (FileSystem as IDisposable)?.Dispose();

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
