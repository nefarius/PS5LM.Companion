using PS5LM.Companion.Core.Consoles;

namespace PS5LM.Companion.Core.Inference;

/// <summary>
/// Configuration pools stay as they were at startup. User pools are stored separately and can change.
/// A stored pool whose alias is also in configuration is ignored.
/// </summary>
public sealed class HybridInferencePools : IInferencePoolSource
{
    private readonly IConsoleRegistry _consoles;
    private readonly IInferencePoolStore? _store;
    private readonly Action<string>? _warn;
    private readonly List<StoredInferencePool> _hidden = [];
    private readonly Lock _gate = new();

    // Serialises whole edits, notifications included, so subscribers see renames in the order they were committed.
    // The router takes its own gate and may then read the pools, so it must never be called while _gate is held.
    private readonly Lock _editOrder = new();
    private State _state;

    public HybridInferencePools(InferenceOptions options, IConsoleRegistry consoles, IInferencePoolStore? store = null, Action<string>? warn = null)
    {
        _consoles = consoles;
        _store = store;
        _warn = warn;
        var pools = options.Pools
            .Select(pair => new InferencePool(pair.Key.Trim().ToLowerInvariant(), pair.Value.Model, Normalize(pair.Value.Consoles), InferencePoolOrigin.Configuration, InferencePoolRules.NormalizeNames(pair.Value.AlternateNames)))
            .ToList();
        if (store is not null)
        {
            foreach (var stored in store.Load())
            {
                if (pools.Any(pool => string.Equals(pool.Alias, stored.Alias, StringComparison.OrdinalIgnoreCase)))
                {
                    warn?.Invoke($"Stored pool '{stored.Alias}' is ignored because configuration already defines that alias.");
                    _hidden.Add(stored);
                    continue;
                }

                var candidate = new InferencePool(stored.Alias, stored.Model, stored.Consoles, InferencePoolOrigin.User, InferencePoolRules.NormalizeNames(stored.AlternateNames));
                var clashes = InferencePoolNames.Conflicts(pools.Append(candidate).Select(p => (p.Alias, p.Names)));
                if (clashes.Count > 0)
                {
                    warn?.Invoke($"Stored pool '{stored.Alias}' is ignored: {string.Join(" ", clashes)}");
                    _hidden.Add(stored);
                    continue;
                }

                pools.Add(candidate);
            }
        }

        _state = State.From(pools);
        _consoles.Changed += OnConsolesChanged;
    }

    public IReadOnlyList<InferencePool> All
    {
        get
        {
            lock (_gate)
            {
                return _state.All;
            }
        }
    }

    public event Action? Changed;

    public event Action<string, string>? AliasChanged;

    public InferencePool? Find(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        lock (_gate)
        {
            return _state.ByAlias.TryGetValue(alias.Trim(), out var pool) ? pool : null;
        }
    }

    public InferencePool? Resolve(string? model)
    {
        lock (_gate)
        {
            return _state.Names.Resolve(model) is { } alias && _state.ByAlias.TryGetValue(alias, out var pool) ? pool : null;
        }
    }

    public PoolEditResult Add(string alias, string model, IReadOnlyList<string> consoles, IReadOnlyList<string>? alternateNames = null) =>
        Edit(alias, model, consoles, replacing: false, newAlias: null, alternateNames);

    public PoolEditResult Update(string alias, string model, IReadOnlyList<string> consoles, string? newAlias = null, IReadOnlyList<string>? alternateNames = null) =>
        Edit(alias, model, consoles, replacing: true, newAlias, alternateNames);

    public PoolEditResult Remove(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return new PoolEditResult(PoolEditStatus.NotFound, "The pool is not configured.");
        }

        var key = alias.Trim().ToLowerInvariant();
        InferencePool? removed;
        lock (_gate)
        {
            if (!_state.ByAlias.TryGetValue(key, out var current))
            {
                return new PoolEditResult(PoolEditStatus.NotFound, $"The pool '{key}' is not configured.");
            }

            if (current.Origin == InferencePoolOrigin.Configuration)
            {
                return new PoolEditResult(PoolEditStatus.ReadOnly, $"'{current.Alias}' comes from configuration and cannot be removed.");
            }

            var backup = _state;
            removed = current;
            try
            {
                _state = State.From(_state.All.Where(pool => !string.Equals(pool.Alias, key, StringComparison.OrdinalIgnoreCase)));
                Persist();
            }
            catch
            {
                _state = backup;
                throw;
            }
        }

        Changed?.Invoke();
        return new PoolEditResult(PoolEditStatus.Ok, null, removed);
    }

    private PoolEditResult Edit(string alias, string model, IReadOnlyList<string> consoles, bool replacing, string? newAlias, IReadOnlyList<string>? alternateNames)
    {
        lock (_editOrder)
        {
            return EditCore(alias, model, consoles, replacing, newAlias, alternateNames);
        }
    }

    private PoolEditResult EditCore(string alias, string model, IReadOnlyList<string> consoles, bool replacing, string? newAlias, IReadOnlyList<string>? alternateNames)
    {
        var key = alias?.Trim().ToLowerInvariant() ?? "";
        var target = newAlias is null ? key : newAlias.Trim().ToLowerInvariant();
        var errors = InferencePoolRules.Errors(target, model, consoles, id => _consoles.Find(id) is not null, alternateNames);
        if (errors.Count > 0)
        {
            return new PoolEditResult(PoolEditStatus.Invalid, string.Join(" ", errors));
        }

        InferencePool edited;
        lock (_gate)
        {
            _state.ByAlias.TryGetValue(key, out var previous);
            var names = alternateNames is null && previous is not null ? previous.Names.ToList() : InferencePoolRules.NormalizeNames(alternateNames);
            var pool = new InferencePool(target, model.Trim(), Normalize(consoles), InferencePoolOrigin.User, names) { Key = previous?.Key ?? Guid.NewGuid() };
            if (!replacing && previous is not null)
            {
                return new PoolEditResult(PoolEditStatus.Conflict, $"A pool with alias '{key}' already exists.");
            }

            if (replacing && previous is null)
            {
                return new PoolEditResult(PoolEditStatus.NotFound, $"The pool '{key}' is not configured.");
            }

            if (previous?.Origin == InferencePoolOrigin.Configuration)
            {
                return new PoolEditResult(PoolEditStatus.ReadOnly, $"'{previous.Alias}' comes from configuration and cannot be changed.");
            }

            if (!string.Equals(target, key, StringComparison.Ordinal) && _state.ByAlias.ContainsKey(target))
            {
                return new PoolEditResult(PoolEditStatus.Conflict, $"A pool with alias '{target}' already exists.");
            }

            // Names kept from the previous pool were checked against the old alias. A rename must not keep the new alias.
            var nameErrors = InferencePoolRules.Errors(target, model, consoles, id => _consoles.Find(id) is not null, names);
            if (nameErrors.Count > 0)
            {
                return new PoolEditResult(PoolEditStatus.Invalid, string.Join(" ", nameErrors));
            }

            var kept = _state.All.Where(item => !string.Equals(item.Alias, key, StringComparison.OrdinalIgnoreCase)).ToList();
            var clashes = InferencePoolNames.Conflicts(kept.Append(pool).Select(p => (p.Alias, p.Names)));
            if (clashes.Count > 0)
            {
                return new PoolEditResult(PoolEditStatus.Conflict, string.Join(" ", clashes));
            }

            var backup = _state;
            try
            {
                _state = State.From(kept.Append(pool));
                Persist();
                edited = pool;
            }
            catch
            {
                _state = backup;
                throw;
            }
        }

        if (replacing && !string.Equals(target, key, StringComparison.Ordinal))
        {
            AliasChanged?.Invoke(key, target);
        }

        Changed?.Invoke();
        return new PoolEditResult(PoolEditStatus.Ok, null, edited);
    }

    private static List<string> Normalize(IReadOnlyList<string> consoles) =>
        consoles.Select(console => console.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();

    private void OnConsolesChanged(ConsoleChange change)
    {
        if (change.Kind == ConsoleChangeKind.Removed && change.Previous is { } removed)
        {
            OnConsoleRemoved(removed.Id);
            return;
        }

        if (!change.IsRename || change.Previous is null || change.Current is null)
        {
            return;
        }

        var from = change.Previous.Id;
        var to = change.Current.Id;
        lock (_gate)
        {
            var poolsChanged = false;
            var next = new List<InferencePool>(_state.All.Count);
            foreach (var pool in _state.All)
            {
                if (pool.Origin == InferencePoolOrigin.User && ReplaceConsole(pool.Consoles, from, to) is { } consoles)
                {
                    next.Add(pool with { Consoles = consoles });
                    poolsChanged = true;
                }
                else
                {
                    next.Add(pool);
                }
            }

            var hiddenChanged = false;
            for (var index = 0; index < _hidden.Count; index++)
            {
                if (ReplaceConsole(_hidden[index].Consoles, from, to) is { } consoles)
                {
                    _hidden[index] = _hidden[index] with { Consoles = consoles };
                    hiddenChanged = true;
                }
            }

            if (!poolsChanged && !hiddenChanged)
            {
                return;
            }

            if (poolsChanged)
            {
                _state = State.From(next);
            }

            // The console rename has already been stored. A disk fault must not undo the pool list in memory
            // or stop subscribers that still have to follow the new id. The next pool save tries again.
            try
            {
                Persist();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warn?.Invoke($"Could not save inference pools after renaming console '{from}' to '{to}': {ex.Message}");
            }
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// A removed console leaves every stored pool, or the stored pool would fail validation on the next start and be withheld
    /// whole. A user pool that has no console left is dropped. Configuration pools are not ours to change.
    /// </summary>
    private void OnConsoleRemoved(string id)
    {
        lock (_gate)
        {
            // The registry frees the id before it publishes the removal. When another console took it since, the
            // memberships under that id are the replacement's to keep. Checked under the lock that pool edits validate
            // under: a pool saved with the replacement cannot slip in between this check and the cleanup.
            if (_consoles.Find(id) is not null)
            {
                return;
            }

            var poolsChanged = false;
            var next = new List<InferencePool>(_state.All.Count);
            foreach (var pool in _state.All)
            {
                if (pool.Origin != InferencePoolOrigin.User || !pool.Consoles.Any(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)))
                {
                    next.Add(pool);
                    continue;
                }

                poolsChanged = true;
                var remaining = pool.Consoles.Where(c => !string.Equals(c, id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (remaining.Count > 0)
                {
                    next.Add(pool with { Consoles = remaining });
                }
            }

            var hiddenChanged = false;
            for (var index = _hidden.Count - 1; index >= 0; index--)
            {
                if (!_hidden[index].Consoles.Any(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                hiddenChanged = true;
                var remaining = _hidden[index].Consoles.Where(c => !string.Equals(c, id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (remaining.Count > 0)
                {
                    _hidden[index] = _hidden[index] with { Consoles = remaining };
                }
                else
                {
                    _hidden.RemoveAt(index);
                }
            }

            if (!poolsChanged && !hiddenChanged)
            {
                return;
            }

            if (poolsChanged)
            {
                _state = State.From(next);
            }

            try
            {
                Persist();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _warn?.Invoke($"Could not save inference pools after removing console '{id}': {ex.Message}");
            }
        }

        Changed?.Invoke();
    }

    private static List<string>? ReplaceConsole(IReadOnlyList<string> consoles, string from, string to)
    {
        if (!consoles.Any(id => string.Equals(id, from, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return consoles
            .Select(id => string.Equals(id, from, StringComparison.OrdinalIgnoreCase) ? to : id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private void Persist()
    {
        if (_store is null)
        {
            return;
        }

        var pools = _state.All
            .Where(pool => pool.Origin == InferencePoolOrigin.User)
            .Select(pool => new StoredInferencePool(pool.Alias, pool.Model, pool.Consoles, pool.Names))
            .ToList();
        foreach (var hidden in _hidden)
        {
            if (pools.Any(pool => string.Equals(pool.Alias, hidden.Alias, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            pools.Add(hidden);
        }

        _store.Save(pools);
    }

    private sealed class State
    {
        public required IReadOnlyList<InferencePool> All { get; init; }

        public required Dictionary<string, InferencePool> ByAlias { get; init; }

        public required InferencePoolNames Names { get; init; }

        public static State From(IEnumerable<InferencePool> pools)
        {
            var ordered = pools.OrderBy(pool => pool.Alias, StringComparer.OrdinalIgnoreCase).ToList();
            return new State
            {
                All = ordered,
                ByAlias = ordered.ToDictionary(pool => pool.Alias, StringComparer.OrdinalIgnoreCase),
                Names = new InferencePoolNames(ordered.Select(pool => (pool.Alias, pool.Names))),
            };
        }
    }
}
