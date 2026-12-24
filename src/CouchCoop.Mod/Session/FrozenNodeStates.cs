using System;
using System.Collections.Generic;

namespace CouchCoop.Mod.Session;

/// <summary>First-write-wins prior state, independent of Godot so freeze/thaw round-trips can be tested.</summary>
internal sealed class FrozenNodeStates<T>
{
    private readonly Dictionary<ulong, T> _prior = [];

    public int Count => _prior.Count;
    public bool Contains(ulong id) => _prior.ContainsKey(id);
    public bool Remember(ulong id, T state) => _prior.TryAdd(id, state);
    public bool TryRemove(ulong id, out T state) => _prior.Remove(id, out state!);

    // Drops bookkeeping only for entries the predicate reports as dead; allocates nothing when all are alive.
    public int PruneDead(Func<ulong, bool> isAlive)
    {
        List<ulong>? dead = null;
        foreach (var (id, _) in _prior)
            if (!isAlive(id)) (dead ??= []).Add(id);
        if (dead is null) return 0;
        foreach (var id in dead) _prior.Remove(id);
        return dead.Count;
    }

    public void Restore(Action<ulong, T> restore)
    {
        foreach (var (id, state) in _prior) restore(id, state);
        _prior.Clear();
    }
}
