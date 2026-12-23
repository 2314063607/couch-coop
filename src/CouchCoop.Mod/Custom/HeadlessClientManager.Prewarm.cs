namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    private readonly Dictionary<int, Guid> _prewarmed = [];
    private readonly HashSet<Guid> _prewarmRequests = [];
    private readonly HashSet<string> _prewarmNames = new(StringComparer.OrdinalIgnoreCase);
    public event Action? PrewarmChanged;
    public int PrewarmedCount { get { lock (_lock) return _prewarmed.Count; } }

    /// <summary>
    /// Snapshot of every live managed process for the host's instance menu. Uses the seat netId as the
    /// stable action identity, including instances outside the current lobby cap and instances retained between games.
    /// </summary>
    public IReadOnlyList<ManagedInstanceDescription> DescribeLiveInstances()
    {
        lock (_lock)
        {
            if (_disposed || _hostExiting) return [];
            var instances = new List<ManagedInstanceDescription>();
            foreach (var (slot, process) in _processBySlot)
            {
                try
                {
                    if (process.HasExited) continue;
                }
                catch
                {
                    continue;
                }
                instances.Add(new ManagedInstanceDescription(
                    SlotToNetId(slot),
                    slot,
                    ClaimedNameForSlotLocked(slot),
                    _prewarmed.ContainsKey(slot),
                    _persistentSlots.Contains(slot),
                    _detachedSlots.Contains(slot)) { Process = process });
            }
            instances.Sort((left, right) => left.NetId.CompareTo(right.NetId));
            return instances;
        }
    }

    public bool TryRenameInstance(ManagedInstanceDescription instance, string requestedName, out string error)
    {
        var name = NormalizeName(requestedName);
        error = "??? 1 ? 64 ??????????????";
        if (name is null || name.Length > 64 || requestedName.Any(char.IsControl)) return false;

        lock (_lock)
        {
            var slot = instance.Slot;
            error = "?????????????????????";
            if (_disposed || _hostExiting || !_processBySlot.TryGetValue(slot, out var process)
                || !ReferenceEquals(process, instance.Process) || SlotToNetId(slot) != instance.NetId
                || ClaimedNameForSlotLocked(slot) != instance.Name) return false;
            try { if (process.HasExited) return false; }
            catch (InvalidOperationException) { return false; }

            error = "????????????";
            if (_prewarmRequests.Any(id => _sessionToSlot.TryGetValue(id, out var pending) && pending == slot))
                return false;
            error = "???????????";
            if (_prewarmNames.Contains(name) || (_nameToSlot.TryGetValue(name, out var owner) && owner != slot))
                return false;

            error = string.Empty;
            if (name == instance.Name) return true;
            RemoveNameForSlotLocked(slot);
            _nameToSlot.Add(name, slot);
            WriteMultiplayerNamesFileLocked(slot, name);
        }
        PrewarmChanged?.Invoke();
        return true;
    }

    public async Task<bool> PrewarmNextSeatAsync(CancellationToken cancellationToken = default, string? name = null)
    {
        if (RunInProgress) return false;
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (name is not null && (name.Length > 64 || name.Any(char.IsControl)))
            throw new ArgumentException("实例名称最多 64 个字符，不能含控制字符", nameof(name));
        var session = Guid.NewGuid();
        lock (_lock)
        {
            if (name is not null && (_nameToSlot.ContainsKey(name) || !_prewarmNames.Add(name))) return false;
            _prewarmRequests.Add(session);
        }
        PrewarmChanged?.Invoke();
        try
        {
            var port = await EnsureHeadlessAsync(session, name, cancellationToken).ConfigureAwait(false);
            if (port is null) return false;
            lock (_lock)
            {
                var slot = (port.Value - HostPort) / PortStep;
                if (!_sessionToSlot.TryGetValue(session, out var bound) || bound != slot) return false;
                _prewarmed[slot] = session;
                _detachedSlots.Add(slot);
            }
            return true;
        }
        catch
        {
            Release(session);
            throw;
        }
        finally
        {
            lock (_lock) _prewarmRequests.Remove(session);
            if (name is not null) { lock (_lock) _prewarmNames.Remove(name); }
            PrewarmChanged?.Invoke();
        }
    }

    private int ClaimPrewarmedLocked(Guid session, string? name, int maxSlot)
    {
        if (_prewarmRequests.Contains(session)) return 0;
        foreach (var (slot, placeholder) in _prewarmed.ToArray())
        {
            if (!_processBySlot.ContainsKey(slot)) { _prewarmed.Remove(slot); continue; }
            if (slot > maxSlot) continue;
            var preparedName = ClaimedNameForSlotLocked(slot);
            if (preparedName is not null && !string.Equals(preparedName, name, StringComparison.OrdinalIgnoreCase)) continue;
            _prewarmed.Remove(slot);
            _sessionToSlot.Remove(placeholder);
            _browserAttempts.Remove(placeholder);
            _sessionToSlot[session] = slot;
            _detachedSlots.Remove(slot);
            RemoveNameForSlotLocked(slot);
            if (name is not null) _nameToSlot[name] = slot;
            WriteMultiplayerNamesFileLocked(slot, name);
            ThreadPool.QueueUserWorkItem(_ => PrewarmChanged?.Invoke());
            return slot;
        }
        return 0;
    }

    private void ForgetPrewarmedLocked(int slot)
    {
        if (!_prewarmed.Remove(slot, out var placeholder)) return;
        _sessionToSlot.Remove(placeholder);
        _browserAttempts.Remove(placeholder);
        ThreadPool.QueueUserWorkItem(_ => PrewarmChanged?.Invoke());
    }

    public void StopPrewarmedSeats()
    {
        var freed = new List<ulong>();
        lock (_lock)
        {
            foreach (var (slot, session) in _prewarmed.ToArray())
            {
                if (_sessionToSlot.TryGetValue(session, out var ownedSlot) && ownedSlot == slot
                    && ReapSeat(SlotToNetId(slot))) freed.Add(SlotToNetId(slot));
                _prewarmed.Remove(slot);
            }
        }
        foreach (var netId in freed) _evictStalePeer?.Invoke(netId);
        PrewarmChanged?.Invoke();
    }

    /// <summary>
    /// Host-controlled shutdown for one managed instance, whether it is prewarmed, claimed by a browser,
    /// detached during a reconnect, or waiting between games. The netId is the stable seat identity.
    /// </summary>
    public bool StopInstance(ulong netId)
    {
        if (!TryNetIdToSlot(netId, SlotCeiling, out var slot)) return false;
        lock (_lock)
        {
            if (_disposed || _hostExiting || !ShutdownSlotLocked(slot, graceful: false)) return false;
            RemoveManualShutdownBindingsLocked(slot);
        }
        EvictStoppedPeers([netId]);
        CouchCoopLog.Stderr($"manual instance shutdown netId={netId} stopped=1");
        PrewarmChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Host-controlled shutdown for every managed instance, whether it is prewarmed, claimed by a browser,
    /// detached during a reconnect, or waiting between games.
    /// </summary>
    public int StopAllInstances()
    {
        var freed = new List<ulong>();
        lock (_lock)
        {
            if (_disposed || _hostExiting) return 0;
            foreach (var slot in _processBySlot.Keys.ToArray())
            {
                var netId = SlotToNetId(slot);
                if (!ShutdownSlotLocked(slot, graceful: false)) continue;
                RemoveManualShutdownBindingsLocked(slot);
                freed.Add(netId);
            }
            _prewarmRequests.Clear();
            _prewarmNames.Clear();
            _browserAttempts.Clear();
            _pendingPeerCleanup.Clear();
        }

        EvictStoppedPeers(freed);
        CouchCoopLog.Stderr($"manual instance shutdown stopped={freed.Count}");
        PrewarmChanged?.Invoke();
        return freed.Count;
    }

    private void RemoveManualShutdownBindingsLocked(int slot)
    {
        foreach (var session in _sessionToSlot.Where(pair => pair.Value == slot).Select(pair => pair.Key).ToArray())
            _sessionToSlot.Remove(session);
        RemoveNameForSlotLocked(slot);
        _pendingPeerCleanup.Remove(slot);
    }

    private void EvictStoppedPeers(IEnumerable<ulong> netIds)
    {
        foreach (var netId in netIds)
        {
            try { _evictStalePeer?.Invoke(netId); }
            catch (Exception exception) { CouchCoopLog.Stderr($"manual instance shutdown peer cleanup failed netId={netId}: {exception.Message}"); }
        }
    }
}
