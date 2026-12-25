using CouchCoop.Mod.Custom;

// Pure-logic and non-seat safety checks for SeatMemoryHygiene. Nothing here touches Godot, native memory APIs
// or timers: in this test process IsHeadlessClient is false (or EngineAvailable is false), so Attach and
// RunSafeCleanupOnce must both be strict no-ops and must never throw.
internal static class SeatMemoryHygieneTests
{
    public static void Run()
    {
        CleanupEnvParsingAcceptsDocumentedValuesAndIgnoresInvalid();
        MinIntervalParsingRejectsInvalidAndClampsValidValues();
        ProcessAndWorkingSetGatesNeverAllowHostOrActiveCapture();
        ThrottleEnforcesMinimumIntervalWithoutStatePolling();
        AttachInNonSeatProcessHasNoSideEffects();
        RunSafeCleanupOnceWithoutEngineNeverThrows();
    }

    private static void CleanupEnvParsingAcceptsDocumentedValuesAndIgnoresInvalid()
    {
        Assert(SeatMemoryHygiene.ParseCleanupEnabled(null), "unset cleanup lever defaults to enabled once attached");
        Assert(SeatMemoryHygiene.ParseCleanupEnabled(""), "empty cleanup lever defaults to enabled");
        Assert(SeatMemoryHygiene.ParseCleanupEnabled("  "), "whitespace cleanup lever defaults to enabled");
        foreach (var onValue in new[] { "on", "ON", " 1 ", "True" })
            Assert(SeatMemoryHygiene.ParseCleanupEnabled(onValue), $"'{onValue}' enables cleanup");

        foreach (var offValue in new[] { "off", "OFF", "0", " false ", "False" })
            Assert(!SeatMemoryHygiene.ParseCleanupEnabled(offValue), $"'{offValue}' disables cleanup");

        foreach (var invalid in new[] { "yes", "2", "enabled", "off please", "\tweird\n" })
            Assert(SeatMemoryHygiene.ParseCleanupEnabled(invalid), $"invalid '{invalid}' falls back to default (enabled)");
    }

    private static void MinIntervalParsingRejectsInvalidAndClampsValidValues()
    {
        var fallback = SeatMemoryHygiene.DefaultMinIntervalMs;
        Assert(fallback == 30_000, "default min interval is 30s");
        foreach (var invalid in new string?[] { null, "", "  ", "abc", "1.5", "-1", "0", "99999999999999999999" })
            Assert(SeatMemoryHygiene.ParseMinIntervalMs(invalid) == fallback, $"invalid interval '{invalid}' uses default");

        Assert(SeatMemoryHygiene.ParseMinIntervalMs(" 45000 ") == 45_000, "valid positive interval is honoured");
        Assert(SeatMemoryHygiene.ParseMinIntervalMs("1") == SeatMemoryHygiene.MinimumAllowedIntervalMs,
            "too-small positive interval is clamped to floor");
        Assert(SeatMemoryHygiene.ParseMinIntervalMs("999999999") == SeatMemoryHygiene.MaximumAllowedIntervalMs,
            "huge positive interval is clamped to ceiling");
    }

    private static void ProcessAndWorkingSetGatesNeverAllowHostOrActiveCapture()
    {
        Assert(!SeatMemoryHygiene.ShouldRunForProcess(false, null), "host process never runs cleanup");
        Assert(!SeatMemoryHygiene.ShouldRunForProcess(false, "on"), "host process never runs cleanup even with env=on");
        Assert(SeatMemoryHygiene.ShouldRunForProcess(true, null), "seat runs cleanup by default");
        Assert(!SeatMemoryHygiene.ShouldRunForProcess(true, "off"), "seat kill switch disables cleanup");

        // Working-set trim rule: Windows + not streaming + (standby or native disconnected) + >=5s idle.
        Assert(SeatMemoryHygiene.ShouldTrimWorkingSet(true, false, true, false, 5_000),
            "standby seat idle 5s may trim working set");
        Assert(SeatMemoryHygiene.ShouldTrimWorkingSet(true, false, false, true, 8_000),
            "disconnected seat idle 8s may trim working set");
        Assert(!SeatMemoryHygiene.ShouldTrimWorkingSet(false, false, true, true, 60_000),
            "non-Windows never calls Windows working-set P/Invoke");
        Assert(!SeatMemoryHygiene.ShouldTrimWorkingSet(true, true, true, true, 60_000),
            "active capture never trims working set");
        Assert(!SeatMemoryHygiene.ShouldTrimWorkingSet(true, false, false, false, 60_000),
            "connected non-standby seat never trims working set");
        Assert(!SeatMemoryHygiene.ShouldTrimWorkingSet(true, false, true, true, 4_999),
            "seat idle <5s never trims working set");
    }

    private static void ThrottleEnforcesMinimumIntervalWithoutStatePolling()
    {
        var throttle = new SeatMemoryHygiene.CleanupThrottle();
        Assert(throttle.TryAcquire(1_000, 30_000), "first cleanup is allowed");
        Assert(!throttle.TryAcquire(30_999, 30_000), "cleanup inside min interval is rejected");
        Assert(throttle.TryAcquire(31_000, 30_000), "cleanup at exact min interval boundary is allowed");
    }

    private static void AttachInNonSeatProcessHasNoSideEffects()
    {
        if (CouchCoop.Mod.CouchCoopMod.IsHeadlessClient) return; // only meaningful in the non-seat test host

        var countBefore = SeatMemoryHygiene.CleanupCount;
        SeatMemoryHygiene.Attach();
        SeatMemoryHygiene.Attach();
        SeatMemoryHygiene.Attach(null);
        Assert(!SeatMemoryHygiene.IsAttached, "Attach is a strict no-op in a non-headless-client process");
        Assert(SeatMemoryHygiene.CleanupCount == countBefore, "Attach never runs cleanup during init in a host/test process");
    }

    private static void RunSafeCleanupOnceWithoutEngineNeverThrows()
    {
        if (CouchCoop.Mod.CouchCoopMod.IsHeadlessClient && CouchCoop.Mod.CouchCoopMod.EngineAvailable)
            return; // defensive: test host is never an engine process

        // Must not throw regardless of reason contents or repeated calls.
        SeatMemoryHygiene.RunSafeCleanupOnce("unit-test-engine-free");
        SeatMemoryHygiene.RunSafeCleanupOnce("unit-test-engine-free");
        SeatMemoryHygiene.RunSafeCleanupOnce("");
        SeatMemoryHygiene.RunSafeCleanupOnce(null!);
        Assert(SeatMemoryHygiene.CleanupCount == 0, "engine-free RunSafeCleanupOnce performs no cleanup pass");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
