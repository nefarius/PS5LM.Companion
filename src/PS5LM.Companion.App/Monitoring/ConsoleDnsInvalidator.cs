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
        _registry.Changed += OnChanged;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The constructor already subscribed, so a test that never starts the host still sees edits. Start is idempotent.
        _registry.Changed -= OnChanged;
        _registry.Changed += OnChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registry.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(ConsoleChange change)
    {
        if (change.Previous is { } previous)
        {
            _cache.Invalidate(previous.Options);
        }

        if (change.Current is { } current)
        {
            _cache.Invalidate(current.Options);
        }
    }
}
