namespace PS5LM.Companion.Core.Abstractions;

/// <summary>
/// Keeps one command's HTTP connections on the address that command started with. An edit can retire that host's
/// sockets without moving a launch that already read the console onto the replacement. The pin is visible to
/// <paramref name="action"/> and the calls it makes, which is what reaches the HTTP handler.
/// </summary>
public interface IPeerPin
{
    Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken);
}
