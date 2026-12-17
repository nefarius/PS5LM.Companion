using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Infrastructure;

namespace PS5LM.Companion.App.Monitoring;

/// <summary>
/// Drops cached addresses when a console is added, edited or removed. The replacement may be a different machine
/// behind the same name, and the next connection has to ask DNS rather than reuse the address just edited away.
/// </summary>
internal sealed class ConsoleDnsInvalidator : IHostedService
{
    private readonly IConsoleRegistry _registry;
    private readonly ConsoleDnsCache _cache;

    public ConsoleDnsInvalidator(IConsoleRegistry registry, ConsoleDnsCache cache)
    {
        _registry = registry;
        _cache = cache;
        _registry.Changing += OnChanging;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The constructor already subscribed, so a test that never starts the host still sees edits. Start is idempotent.
        _registry.Changing -= OnChanging;
        _registry.Changing += OnChanging;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registry.Changing -= OnChanging;
        return Task.CompletedTask;
    }

    private void OnChanging(ConsoleChange change)
    {
        // Before the registry publishes the replacement, and only for the console that is changing. Another console
        // keeps the sockets that match the status already observed for it.
        _cache.DropDestinations(change.Previous?.Options, change.Current?.Options, change.UnchangedOptions);
    }
}
