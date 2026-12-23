namespace CouchCoop.Mod.Session;

/// <summary>
/// One live headless process owned by <see cref="HeadlessClientManager"/> and offered in the host's instance menu.
/// </summary>
/// <param name="NetId">Stable seat identity used to stop this exact managed instance.</param>
/// <param name="Slot">Human-readable seat slot; actions continue to use <paramref name="NetId"/>.</param>
/// <param name="Name">Display name claimed for this seat, or null for an unnamed prewarmed instance.</param>
/// <param name="Prewarmed">Whether the process is an unclaimed prewarmed seat.</param>
/// <param name="Persistent">Whether the process is retained for the host's next multiplayer game.</param>
/// <param name="Detached">Whether the process is retained while its browser reconnects or the host waits.</param>
public readonly record struct ManagedInstanceDescription(
    ulong NetId,
    int Slot,
    string? Name,
    bool Prewarmed,
    bool Persistent,
    bool Detached)
{
    internal IHeadlessProcess? Process { get; init; }
}
