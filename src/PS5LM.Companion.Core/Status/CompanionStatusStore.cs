using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Holds the latest <see cref="CompanionStatus"/> and tells subscribers (Blazor circuits, the REST layer)
/// when it changes. This is the small live-update bus: pages read <see cref="Current"/> and re-render on <see cref="Changed"/>.
/// </summary>
public sealed class CompanionStatusStore
{
    private readonly Lock _gate = new();

    private volatile CompanionStatus _current = CompanionStatus.Initial;

    public CompanionStatus Current => _current;

    public event Action<CompanionStatus>? Changed;

    public void Publish(CompanionStatus status)
    {
        lock (_gate)
        {
            _current = status;
        }

        Changed?.Invoke(status);
    }

    /// <summary>
    /// Replaces the status with a function of the current one, atomically: a concurrent <see cref="Publish"/> or
    /// <see cref="Update"/> cannot be lost between the read and the write. <paramref name="change"/> runs under the lock.
    /// </summary>
    public CompanionStatus Update(Func<CompanionStatus, CompanionStatus> change)
    {
        CompanionStatus next;
        lock (_gate)
        {
            next = change(_current);
            _current = next;
        }

        Changed?.Invoke(next);
        return next;
    }
}
