using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Models;

namespace PS5LM.Companion.Core.Inference;

public enum AdmissionFailure
{
    None = 0,

    /// <summary>No pool has this alias.</summary>
    UnknownModel,

    /// <summary>No console in the pool is serving the configured model right now.</summary>
    NoReplica,

    /// <summary>Every replica is busy and the wait queue is full.</summary>
    QueueFull,

    /// <summary>Every replica stayed busy until the queue timeout.</summary>
    Timeout,
}

/// <summary>How a request's affinity key shaped the choice of console.</summary>
public enum AffinityOutcome
{
    /// <summary>No key, or affinity is off.</summary>
    None = 0,

    /// <summary>The key was not known: the console was chosen normally and remembered.</summary>
    New,

    /// <summary>The console that served the conversation last was chosen again.</summary>
    Hit,

    /// <summary>The previous console was busy or not serving: another one was chosen and remembered.</summary>
    Moved,
}

/// <summary>The outcome of asking for a replica: a lease on one console, or the reason there is none.</summary>
public sealed record InferenceAdmission(InferenceLease? Lease, AdmissionFailure Failure, string? Message, string? Pool = null, AffinityOutcome Affinity = AffinityOutcome.None)
{
    public static InferenceAdmission Fail(AdmissionFailure failure, string message) => new(null, failure, message);
}

/// <summary>One request's hold on a console. Disposing it frees the slot and admits the next waiting request.</summary>
public sealed class InferenceLease
{
    private readonly InferenceRouter _router;
    private readonly ConsoleSlot _slot;
    private int _released;

    internal InferenceLease(InferenceRouter router, ConsoleRuntime console, ConsoleSlot slot, CompanionStatus observed)
    {
        _router = router;
        _slot = slot;
        Console = console;
        PeerAddress = observed.LlamaPeerAddress;
        ObservedModel = observed.LoadedModel;
    }

    public ConsoleRuntime Console { get; }

    public string? PeerAddress { get; }

    public string? ObservedModel { get; }

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _router.Release(_slot);
        }
    }
}

/// <summary>
/// The router's accounting for one console runtime, held by every lease taken on it. Slots are keyed by runtime
/// instance, not by id: a replacement that reuses an id has its own slot, and a late removal notice only drops the
/// slot of the runtime that was removed. A slot follows its console through a rename or replacement; when the new
/// runtime already took a slot, the two are merged and the old one forwards to the survivor.
/// </summary>
internal sealed class ConsoleSlot
{
    /// <summary>Set once this slot was merged into another; leases that still hold it release there.</summary>
    public ConsoleSlot? MergedInto { get; set; }

    public int Active { get; set; }

    public long LastAssigned { get; set; }

    public DateTimeOffset? LastReleased { get; set; }

    /// <summary>True while the console was removed and its leases are still draining; a successor of the same id adopts the slot.</summary>
    public bool Retired { get; set; }
}

/// <summary>Why one configured console is or is not serving a pool.</summary>
public sealed record ReplicaSnapshot(string ConsoleId, CompanionLifecycle Lifecycle, string? LoadedModel, int ActiveRequests, bool Eligible, string Reason, string? LoadingModel = null);

/// <summary>One public model alias with its replicas.</summary>
public sealed record PoolSnapshot(string Alias, string Model, int EligibleReplicas, IReadOnlyList<ReplicaSnapshot> Replicas, InferencePoolOrigin Origin = InferencePoolOrigin.Configuration, IReadOnlyList<string>? AlternateNames = null);

/// <summary>
/// Chooses which console serves a request. A console is a candidate only while it reports the pool's model as
/// loaded and is serving; among candidates with a free slot the least busy wins, and a request waits (bounded)
/// when all are full. The router never retries: a generation that may have started is not repeated elsewhere.
/// </summary>
public sealed class InferenceRouter
{
    private readonly IConsoleRegistry _registry;
    private readonly InferenceOptions _options;
    private readonly IInferencePoolSource? _pools;
    private readonly object _gate = new();
    private readonly Dictionary<ConsoleRuntime, ConsoleSlot> _slots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, ConsoleSlot> _retired = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Affinity> _affinity = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly LinkedList<Waiter> _waiters = new();
    private long _sequence;

    private const int MaxAffinityEntries = 1024;

    public InferenceRouter(IConsoleRegistry registry, InferenceOptions options, IInferencePoolSource? pools = null, TimeProvider? time = null)
    {
        _registry = registry;
        _options = options;
        _pools = pools;
        _time = time ?? TimeProvider.System;
        _registry.Changed += OnRegistryChanged;
        if (pools is not null)
        {
            pools.AliasChanged += OnPoolAliasChanged;
            pools.Changed += OnPoolsChanged;
        }
    }

    public bool Enabled => PoolPairs().Any();

    /// <summary>The configured aliases, in alphabetical order.</summary>
    public IReadOnlyList<string> Aliases => PoolPairs().Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();

    public bool HasAlias(string alias) =>
        _pools is null ? _options.Pools.ContainsKey(alias) : _pools.Find(alias) is not null;

    /// <summary>The only alias when exactly one pool exists; used when a request names no model.</summary>
    public string? SoleAlias
    {
        get
        {
            var pairs = PoolPairs().ToList();
            return pairs.Count == 1 ? pairs[0].Key : null;
        }
    }

    /// <param name="onlyConsole">Restricts the choice to one console of the pool, for tests that must reach a specific replica.</param>
    /// <param name="alias">A pool alias, or any alternate name or prefix that resolves to one.</param>
    /// <param name="affinityKey">Identifies a conversation; its requests prefer the console that served it last, which still holds its prompt cache.</param>
    public async Task<InferenceAdmission> AcquireAsync(string alias, CancellationToken cancellationToken, string? onlyConsole = null, string? affinityKey = null)
    {
        var requested = alias;
        Waiter waiter;
        LinkedListNode<Waiter> node;
        lock (_gate)
        {
            if (!TryGetPool(alias, out var pool, out var resolved, out var poolKey))
            {
                return InferenceAdmission.Fail(AdmissionFailure.UnknownModel, $"The model '{requested}' is not served by this gateway.");
            }

            alias = resolved;
            var eligible = Eligible(pool, onlyConsole);
            if (eligible.Count == 0)
            {
                return InferenceAdmission.Fail(AdmissionFailure.NoReplica, $"No console is serving '{alias}' right now.");
            }

            // Requests already waiting for this pool go first: a free slot is theirs, not a new arrival's.
            if (_waiters.Count > 0)
            {
                Dispatch();
            }

            // Dispatch() already gave every free replica to the oldest waiter that can use it, so a replica that is
            // still free is of no use to anyone queued (a self-test waiting for its own console, say).
            if (Pick(alias, poolKey, eligible, affinityKey) is ({ } picked, var outcome))
            {
                return Take(picked, pool, alias, outcome);
            }

            if (_waiters.Count >= _options.MaxQueuedRequests)
            {
                return InferenceAdmission.Fail(AdmissionFailure.QueueFull, $"Every console serving '{alias}' is busy and the queue is full.");
            }

            // The key comes from the same resolution as the configuration that was just checked.
            waiter = new Waiter(alias, onlyConsole, affinityKey, poolKey);
            node = _waiters.AddLast(waiter);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.QueueTimeoutSeconds), _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            while (true)
            {
                try
                {
                    return await waiter.Completion.Task.WaitAsync(TimeSpan.FromSeconds(1), _time, linked.Token);
                }
                catch (TimeoutException)
                {
                    // Replicas can change state without a lease being released: look again.
                    lock (_gate)
                    {
                        Dispatch();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (waiter.Completion.Task.IsCompletedSuccessfully)
                {
                    // Admitted at the same moment the wait ended: hand the slot back, or the caller's cancellation wins.
                    var admission = waiter.Completion.Task.Result;
                    if (admission.Lease is null || !cancellationToken.IsCancellationRequested)
                    {
                        return admission;
                    }

                    admission.Lease.Release();
                }
                else
                {
                    _waiters.Remove(node);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return InferenceAdmission.Fail(AdmissionFailure.Timeout, $"Every console serving '{alias}' stayed busy for {_options.QueueTimeoutSeconds} seconds.");
        }
    }

    public IReadOnlyList<PoolSnapshot> Snapshot()
    {
        lock (_gate)
        {
            return PoolPairs()
                .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p =>
                {
                    var replicas = p.Value.Consoles
                        .Select(id => _registry.Find(id) is { } console
                            ? Describe(console, p.Value)
                            : new ReplicaSnapshot(id, CompanionLifecycle.Disconnected, null, 0, false, "Console is not configured."))
                        .ToList();
                    return new PoolSnapshot(p.Key, p.Value.Model, replicas.Count(r => r.Eligible), replicas, p.Origin, p.Value.AlternateNames);
                })
                .ToList();
        }
    }

    internal void Release(ConsoleSlot slot)
    {
        lock (_gate)
        {
            // The slot is the one the lease took (or the one it was merged into), whatever the console is called now.
            while (slot.MergedInto is { } survivor)
            {
                slot = survivor;
            }

            slot.Active = Math.Max(0, slot.Active - 1);
            slot.LastReleased = _time.GetUtcNow();
            if (slot.Retired && slot.Active == 0)
            {
                slot.Retired = false;
                foreach (var id in _retired.Where(pair => ReferenceEquals(pair.Value, slot)).Select(pair => pair.Key).ToList())
                {
                    _retired.Remove(id);
                }
            }

            Dispatch();
        }
    }

    private ReplicaSnapshot Describe(ConsoleRuntime console, InferencePoolOptions pool)
    {
        var status = console.Store.Current;
        var reason = EligibilityReason(status, pool);
        return new ReplicaSnapshot(console.Id, status.Lifecycle, status.LoadedModel, ActiveOf(console), reason is null, reason ?? "Serving the model.", status.LoadingModel);
    }

    private static string? EligibilityReason(CompanionStatus status, InferencePoolOptions pool)
    {
        if (status.Lifecycle is not (CompanionLifecycle.Ready or CompanionLifecycle.Generating))
        {
            return status.Lifecycle == CompanionLifecycle.Loading && status.LoadingModel is { } loading
                ? $"Not serving (loading {loading})."
                : $"Not serving (lifecycle {status.Lifecycle}).";
        }

        return ModelNames.MatchesConfigured(status.LoadedModel, pool.Model)
            ? null
            : $"Loaded model is '{status.LoadedModel ?? "unknown"}', not '{pool.Model}'.";
    }

    private List<ConsoleRuntime> Eligible(InferencePoolOptions pool, string? onlyConsole = null) =>
        pool.Consoles
            .Where(id => onlyConsole is null || id.Equals(onlyConsole, StringComparison.OrdinalIgnoreCase))
            .Select(id => _registry.Find(id))
            .Where(c => c is not null && EligibilityReason(c.Store.Current, pool) is null)
            .Select(c => c!)
            .ToList();

    /// <summary>
    /// The console for a request: the one that served the conversation last when it has a free slot (its prompt cache is
    /// still there), else the least busy eligible console with a free slot. Runs under the lock; remembers the choice.
    /// </summary>
    private (ConsoleRuntime? Console, AffinityOutcome Outcome) Pick(string alias, Guid? poolKey, List<ConsoleRuntime> eligible, string? key)
    {
        var free = eligible.Where(c => ActiveOf(c) < _options.MaxConcurrentPerConsole).ToList();
        if (free.Count == 0)
        {
            return (null, AffinityOutcome.None);
        }

        var tracked = key is not null && _options.AffinityMinutes > 0;
        string? entryKey = null;
        string? previous = null;
        if (tracked)
        {
            // A pool is identified by its key where it has one, so a rename (committed before its notice arrives) keeps
            // its conversations; a static pool has no key and no rename, and is identified by its alias.
            entryKey = $"{(poolKey is { } stable ? stable.ToString("N") : alias)}\n{key}";
            if (_affinity.TryGetValue(entryKey, out var entry))
            {
                if (_time.GetUtcNow() - entry.LastUsed <= TimeSpan.FromMinutes(_options.AffinityMinutes)
                    && (entry.PoolKey is null || poolKey is null || entry.PoolKey == poolKey))
                {
                    previous = entry.ConsoleId;
                }
                else
                {
                    _affinity.Remove(entryKey);
                }
            }
        }

        var affine = previous is null ? null : free.FirstOrDefault(c => c.Id.Equals(previous, StringComparison.OrdinalIgnoreCase));
        var picked = affine ?? free
            .OrderBy(c => ActiveOf(c))
            .ThenBy(c => IsGenerating(c) ? 1 : 0)
            .ThenBy(c => SlotOf(c)?.LastAssigned ?? 0)
            .First();

        if (!tracked)
        {
            return (picked, AffinityOutcome.None);
        }

        Remember(entryKey!, picked, poolKey);
        return (picked, affine is not null ? AffinityOutcome.Hit : previous is not null ? AffinityOutcome.Moved : AffinityOutcome.New);
    }

    /// <summary>
    /// The status is polled every few seconds, so right after the gateway released a console it can still read
    /// Generating. Only a /metrics observation made after the last release shows load from somewhere else.
    /// </summary>
    private bool IsGenerating(ConsoleRuntime console)
    {
        var status = console.Store.Current;
        var observedAt = status.Telemetry?.SampledAt ?? status.UpdatedAt;
        return status.Lifecycle == CompanionLifecycle.Generating
               && (SlotOf(console) is not { LastReleased: { } released } || observedAt > released);
    }

    private void Remember(string entryKey, ConsoleRuntime console, Guid? poolKey)
    {
        var now = _time.GetUtcNow();
        if (!_affinity.ContainsKey(entryKey) && _affinity.Count >= MaxAffinityEntries)
        {
            var ttl = TimeSpan.FromMinutes(_options.AffinityMinutes);
            foreach (var expired in _affinity.Where(pair => now - pair.Value.LastUsed > ttl).Select(pair => pair.Key).ToList())
            {
                _affinity.Remove(expired);
            }

            if (_affinity.Count >= MaxAffinityEntries)
            {
                _affinity.Remove(_affinity.MinBy(pair => pair.Value.LastUsed).Key);
            }
        }

        _affinity[entryKey] = new Affinity(console.Id, now, poolKey, console, ++_sequence);
    }

    /// <summary>
    /// One conversation's last console, with the identity of the pool that chose it (an alias can be reused by another
    /// pool), the runtime that earned it (a replacement or removal only touches entries of its own runtime) and an
    /// assignment sequence that orders entries recorded at the same instant.
    /// </summary>
    private readonly record struct Affinity(string ConsoleId, DateTimeOffset LastUsed, Guid? PoolKey, ConsoleRuntime? Runtime, long Sequence);

    /// <summary>
    /// The accounting of <paramref name="console"/>. A replacement is visible through the registry before its notice
    /// reaches this router, so it takes over its predecessor's slot here, before it can be admitted to: the console's
    /// concurrency limit holds across the replacement.
    /// </summary>
    private ConsoleSlot? SlotOf(ConsoleRuntime console)
    {
        if (_slots.TryGetValue(console, out var slot))
        {
            return slot;
        }

        if (console.Predecessor is { } previous && _slots.Remove(previous, out slot))
        {
            _slots[console] = slot;
            return slot;
        }

        // A console removed and added again under the same id inherits the requests still streaming from its
        // predecessor, so the per-console limit holds across the removal. The registry publishes the successor before
        // the removal notice reaches this router, so the predecessor's slot may still be live: adopt it here, or the
        // successor could be admitted past the limit.
        var removed = _slots.Keys.FirstOrDefault(other =>
            !ReferenceEquals(other, console)
            && other.Id.Equals(console.Id, StringComparison.OrdinalIgnoreCase)
            && !ReferenceEquals(_registry.Find(other.Id), other));
        if (removed is not null && _slots.Remove(removed, out slot))
        {
            _slots[console] = slot;
            return slot;
        }

        if (_retired.Remove(console.Id, out slot))
        {
            slot.Retired = false;
            _slots[console] = slot;
            return slot;
        }

        return null;
    }

    private InferenceAdmission Take(ConsoleRuntime console, InferencePoolOptions pool, string alias, AffinityOutcome outcome)
    {
        var observed = console.Store.Current;
        if (EligibilityReason(observed, pool) is { } reason)
        {
            return InferenceAdmission.Fail(AdmissionFailure.NoReplica, reason);
        }

        var slot = SlotOf(console);
        if (slot is null)
        {
            slot = new ConsoleSlot();
            _slots[console] = slot;
        }

        slot.Active++;
        slot.LastAssigned = ++_sequence;
        return new InferenceAdmission(new InferenceLease(this, console, slot, observed), AdmissionFailure.None, null, alias, outcome);
    }

    private int ActiveOf(ConsoleRuntime console) => SlotOf(console)?.Active ?? 0;

    /// <summary>Admits waiting requests, oldest first, while a free replica exists. Runs under the lock.</summary>
    private void Dispatch()
    {
        for (var node = _waiters.First; node is not null;)
        {
            var next = node.Next;
            var waiter = node.Value;
            if (!TryGetWaiterPool(waiter, out var pool, out var poolKey))
            {
                _waiters.Remove(node);
                waiter.Completion.TrySetResult(InferenceAdmission.Fail(AdmissionFailure.UnknownModel, $"The model '{waiter.Alias}' is not served by this gateway."));
                node = next;
                continue;
            }

            var eligible = Eligible(pool, waiter.OnlyConsole);
            if (eligible.Count == 0)
            {
                _waiters.Remove(node);
                waiter.Completion.TrySetResult(InferenceAdmission.Fail(AdmissionFailure.NoReplica, $"No console is serving '{waiter.Alias}' any more."));
            }
            else if (Pick(waiter.Alias, poolKey, eligible, waiter.AffinityKey) is ({ } picked, var outcome))
            {
                _waiters.Remove(node);
                waiter.Completion.TrySetResult(Take(picked, pool, waiter.Alias, outcome));
            }

            node = next;
        }
    }

    /// <summary>
    /// The pool a queued request waits for. A waiter that knows its pool's identity follows that pool, even when its
    /// alias now names another pool whose rename notice has not arrived yet; a pool that is gone fails the waiter.
    /// </summary>
    private bool TryGetWaiterPool(Waiter waiter, out InferencePoolOptions pool, out Guid? poolKey)
    {
        if (_pools is not null && waiter.PoolKey is { } key)
        {
            var found = _pools.All.FirstOrDefault(candidate => candidate.Key == key);
            if (found is null)
            {
                pool = null!;
                poolKey = null;
                return false;
            }

            waiter.Alias = found.Alias;
            pool = ToOptions(found);
            poolKey = key;
            return true;
        }

        return TryGetPool(waiter.Alias, out pool, out _, out poolKey);
    }

    private void OnRegistryChanged(ConsoleChange change)
    {
        if (change.Kind == ConsoleChangeKind.Removed && change.Previous is { } removed)
        {
            lock (_gate)
            {
                // Only the removed runtime's accounting goes: a replacement that reused the id has a slot of its own.
                if (_slots.Remove(removed, out var retiring) && retiring.Active > 0)
                {
                    // Requests are still streaming from the removed console. If the same id already has a successor
                    // with its own slot, count them there; otherwise hold the slot until a successor appears or it drains.
                    if (_registry.Find(removed.Id) is { } successor && !ReferenceEquals(successor, removed) && _slots.TryGetValue(successor, out var live))
                    {
                        live.Active += retiring.Active;
                        live.LastAssigned = Math.Max(live.LastAssigned, retiring.LastAssigned);
                        retiring.MergedInto = live;
                    }
                    else
                    {
                        retiring.Retired = true;
                        _retired[removed.Id] = retiring;
                    }
                }

                foreach (var key in _affinity.Where(pair => ReferenceEquals(pair.Value.Runtime, removed)).Select(pair => pair.Key).ToList())
                {
                    _affinity.Remove(key);
                }

                // Waiters that depended on this console are re-dispatched or failed.
                Dispatch();
            }

            return;
        }

        if (change.Kind != ConsoleChangeKind.Replaced || change.Previous is null || change.Current is null)
        {
            return;
        }

        var from = change.Previous.Id;
        var to = change.Current.Id;
        lock (_gate)
        {
            // Conversations the old runtime served now belong to its replacement, under the new id after a rename. Entries
            // the replacement earned itself before this notice are already its own and stay as they are.
            foreach (var key in _affinity.Keys.ToList())
            {
                var entry = _affinity[key];
                if (ReferenceEquals(entry.Runtime, change.Previous))
                {
                    _affinity[key] = entry with { ConsoleId = to, Runtime = change.Current };
                }
            }

            // Leases taken before the replacement keep their slot, so it moves with the console. The new runtime may
            // already have been admitted to (the registry publishes it before this notice): keep both sets of leases.
            // A console re-added under the id of a removed one and renamed before the router ever looked at it has no slot
            // yet; the removed console's draining leases wait under the old id and move on with it.
            if (!_slots.Remove(change.Previous, out var slot) && _retired.Remove(from, out slot))
            {
                slot.Retired = false;
            }

            if (slot is not null)
            {
                if (_slots.TryGetValue(change.Current, out var existing))
                {
                    existing.Active += slot.Active;
                    existing.LastAssigned = Math.Max(existing.LastAssigned, slot.LastAssigned);
                    existing.LastReleased = existing.LastReleased is { } a && slot.LastReleased is { } b ? (a > b ? a : b) : existing.LastReleased ?? slot.LastReleased;
                    slot.MergedInto = existing;
                }
                else
                {
                    _slots[change.Current] = slot;
                }
            }

            Dispatch();
        }
    }

    private void OnPoolsChanged()
    {
        lock (_gate)
        {
            // A deleted pool takes its conversations' affinity with it. A renamed one was moved by OnPoolAliasChanged.
            if (_affinity.Count > 0 && _pools is not null)
            {
                // Keyed by pool identity where known: a pool that was only renamed (its notice may still be on the way) is alive.
                var live = _pools.All.Select(pool => pool.Key).ToHashSet();
                foreach (var key in _affinity.Keys.ToList())
                {
                    var alias = key[..key.IndexOf('\n')];
                    var gone = _affinity[key].PoolKey is { } poolKey ? !live.Contains(poolKey) : _pools.Find(alias) is null;
                    if (gone)
                    {
                        _affinity.Remove(key);
                    }
                }
            }

            Dispatch();
        }
    }

    private void OnPoolAliasChanged(string from, string to)
    {
        lock (_gate)
        {
            // Conversations are keyed by pool identity (see Pick), so they stay with a renamed pool by themselves. Only
            // requests still queued under the old alias follow the rename, and only those of the pool that was renamed.
            var renamed = _pools?.Find(to)?.Key;
            foreach (var waiter in _waiters.Where(w => string.Equals(w.Alias, from, StringComparison.OrdinalIgnoreCase) && (renamed is null || w.PoolKey is null || w.PoolKey == renamed)))
            {
                waiter.Alias = to;
            }
        }
    }

    private bool TryGetPool(string alias, out InferencePoolOptions pool) => TryGetPool(alias, out pool, out _, out _);

    /// <summary>Resolves <paramref name="alias"/> once: the configuration, the alias it resolved to and the pool's identity all describe the same pool.</summary>
    private bool TryGetPool(string alias, out InferencePoolOptions pool, out string resolved, out Guid? poolKey)
    {
        resolved = alias;
        poolKey = null;
        if (_pools is null)
        {
            var names = new InferencePoolNames(_options.Pools.Select(p => (p.Key, (IReadOnlyList<string>)p.Value.AlternateNames)));
            if (names.Resolve(alias) is { } key && _options.Pools.TryGetValue(key, out pool!))
            {
                resolved = key;
                return true;
            }

            pool = null!;
            return false;
        }

        var found = _pools.Resolve(alias);
        if (found is null)
        {
            pool = null!;
            return false;
        }

        pool = ToOptions(found);
        resolved = found.Alias;
        poolKey = found.Key;
        return true;
    }

    private static InferencePoolOptions ToOptions(InferencePool found) =>
        new() { Model = found.Model, Consoles = found.Consoles.ToList(), AlternateNames = found.Names.ToList() };
    private IEnumerable<(string Key, InferencePoolOptions Value, InferencePoolOrigin Origin)> PoolPairs()
    {
        if (_pools is null)
        {
            return _options.Pools.Select(pair => (pair.Key, pair.Value, InferencePoolOrigin.Configuration));
        }

        return _pools.All.Select(pool => (
            pool.Alias,
            new InferencePoolOptions { Model = pool.Model, Consoles = pool.Consoles.ToList(), AlternateNames = pool.Names.ToList() },
            pool.Origin));
    }

    private sealed class Waiter(string alias, string? onlyConsole, string? affinityKey, Guid? poolKey)
    {
        /// <summary>The identity of the pool the request was admitted to; an alias can be reused by another pool.</summary>
        public Guid? PoolKey { get; } = poolKey;

        public string? AffinityKey { get; } = affinityKey;

        public string? OnlyConsole { get; } = onlyConsole;

        public string Alias { get; set; } = alias;

        public TaskCompletionSource<InferenceAdmission> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
