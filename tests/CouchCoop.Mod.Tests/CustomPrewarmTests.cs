using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Session;
using CouchCoop.Mod.Tests;

internal static class CustomPrewarmTests
{
    public static async Task RunAsync()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => new Process(++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        if (!await manager.PrewarmNextSeatAsync() || manager.PrewarmedCount != 1)
            throw new Exception("Prewarm did not publish a ready seat.");
        var first = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alice", default);
        if (first != 13357 || launches != 1 || manager.PrewarmedCount != 0)
            throw new Exception("A new name failed to claim the prewarmed seat.");
        if (!await manager.PrewarmNextSeatAsync()) throw new Exception("Second prewarm failed.");
        manager.StopPrewarmedSeats();
        if (manager.PrewarmedCount != 0 || manager.CountLiveSeatProcesses() != 1)
            throw new Exception("Stopping prewarmed seats affected a claimed player.");
        if (!await manager.PrewarmNextSeatAsync()) throw new Exception("Prewarm after stop failed.");
        manager.ReapDetachedSlots();
        if (manager.CountLiveSeatProcesses() != 1) throw new Exception("Host cleanup retained an unclaimed seat.");
        if (!await manager.PrewarmNextSeatAsync()) throw new Exception("Bound-seat prewarm failed.");
        var bound = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default, targetNetId: 1003);
        if (bound != 13367 || manager.PrewarmedCount != 0)
            throw new Exception("A roster seat claim retained a prewarm placeholder.");
        manager.StopPrewarmedSeats();
        if (manager.CountLiveSeatProcesses() != 2) throw new Exception("Roster claim was stopped.");
        using var named = new HeadlessClientManager(_ => new Process(++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        if (!await named.PrewarmNextSeatAsync(name: "  Carol  ")) throw new Exception("Named prewarm failed.");
        var readyLaunches = launches;
        if (await named.PrewarmNextSeatAsync(name: "CAROL") || launches != readyLaunches)
            throw new Exception("Duplicate prewarm name launched another process.");
        var other = await named.EnsureHeadlessAsync(Guid.NewGuid(), "Dan", default);
        if (other != 13367 || named.PrewarmedCount != 1) throw new Exception("Other name consumed a reserved seat.");
        var carol = await named.EnsureHeadlessAsync(Guid.NewGuid(), "carol", default);
        if (carol != 13357 || named.PrewarmedCount != 0) throw new Exception("Same name did not claim the reserved instance.");
        named.StopPrewarmedSeats();
        if (named.CountLiveSeatProcesses() != 2) throw new Exception("Named claimed seat was stopped.");
        using var stopped = new HeadlessClientManager(_ => new Process(++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        await stopped.PrewarmNextSeatAsync(name: "Eve"); stopped.StopPrewarmedSeats();
        if (!await stopped.PrewarmNextSeatAsync(name: "Eve")) throw new Exception("Stop retained the reserved name.");

        await RetainsInstancesAcrossGamesAsync();
        await RejoinRequestReachesRetainedInstanceAsync();
        await RenamesSelectedInstanceAsync();
        await StopsOnlyTheSelectedInstanceAsync();
        await StopsSelectedPrewarmedInstanceAsync();
        await PrewarmsMultipleInstancesConcurrentlyAsync();
    }

    private static async Task RenamesSelectedInstanceAsync()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => new Process(++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        await manager.PrewarmNextSeatAsync();
        await manager.PrewarmNextSeatAsync(name: "Other");
        var first = manager.DescribeLiveInstances()[0];
        foreach (var invalid in new[] { " ", "OTHER", "bad\nname", new string('x', 65) })
            if (manager.TryRenameInstance(first, invalid, out _))
                throw new Exception("Invalid or duplicate rename was accepted.");
        if (!manager.TryRenameInstance(first, "  Alice  ", out _)
            || manager.TryRenameInstance(first, "Stale", out _)
            || manager.DescribeLiveInstances() is not [{ Name: "Alice", Prewarmed: true }, { Name: "Other" }]
            || await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alice", default) != 13357)
            throw new Exception("Renamed prewarm did not retain its seat.");
        var claimed = manager.DescribeLiveInstances()[0];
        if (!manager.TryRenameInstance(claimed, "??", out _) || manager.HasNameClaim("Alice")
            || await manager.EnsureHeadlessAsync(Guid.NewGuid(), "??", default) != 13357 || launches != 2)
            throw new Exception("Rename did not transfer the name claim in place.");
        var old = manager.DescribeLiveInstances()[0];
        if (!manager.StopInstance(old.NetId) || !await manager.PrewarmNextSeatAsync(name: "??")
            || manager.DescribeLiveInstances()[0].NetId != old.NetId
            || manager.TryRenameInstance(old, "Stale", out _))
            throw new Exception("An old editor could rename a replacement process.");
    }

    private static async Task RetainsInstancesAcrossGamesAsync()
    {
        var launches = 0;
        Process? ann = null;
        using var manager = new HeadlessClientManager(_ =>
        {
            ann = new Process(++launches);
            return ann;
        }, (_, _) => Task.FromResult(true), registerProcessExit: false);
        var browser = Guid.NewGuid();
        if (await manager.EnsureHeadlessAsync(browser, "Ann", default) != 13357)
            throw new Exception("Cross-game test could not launch its claimed seat.");

        if (manager.PrepareForNextGame() != 1) throw new Exception("PrepareForNextGame did not retain the live seat.");
        BrowserDisconnectSeat.Apply(manager, browser, () => false,
            _ => throw new Exception("A retained seat must not evict its peer on browser disconnect."),
            _ => throw new Exception("A retained seat must not clear its name on browser disconnect."));
        manager.ReapDetachedSlots();
        if (ann is null || ann.HasExited || manager.CountLiveSeatProcesses() != 1)
            throw new Exception("A completed-game seat closed or was reaped automatically.");

        if (!manager.StopInstance(1002) || !ann.HasExited || manager.CountLiveSeatProcesses() != 0
            || manager.HasNameClaim("Ann"))
            throw new Exception("Manual shutdown did not close and release the retained seat.");

        using var prewarmed = new HeadlessClientManager(_ => new Process(++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        if (!await prewarmed.PrewarmNextSeatAsync(name: "Keep")) throw new Exception("Retained-seat prewarm failed.");
        prewarmed.PrepareForNextGame();
        prewarmed.ReapDetachedSlots();
        if (prewarmed.CountLiveSeatProcesses() != 1)
            throw new Exception("A retained prewarmed instance was reaped across games.");
        if (prewarmed.StopAllInstances() != 1 || prewarmed.CountLiveSeatProcesses() != 0
            || !await prewarmed.PrewarmNextSeatAsync(name: "Keep"))
            throw new Exception("Manual shutdown did not release the retained prewarmed name.");
        prewarmed.StopAllInstances();
    }

    private static async Task RejoinRequestReachesRetainedInstanceAsync()
    {
        var process = new Process(9100);
        using var manager = new HeadlessClientManager(_ => process,
            (_, _) => Task.FromResult(true), registerProcessExit: false);
        manager.ConfigureConnectionMonitoring(_ => true, () => 12345);
        var session = HeadlessConnectionLifecycleTests.BeginAttempt();
        var joining = manager.EnsureHeadlessAsync(session, "Rejoin", default);
        var control = await HeadlessConnectionLifecycleTests.WaitForControlAsync(session);
        HeadlessConnectionLifecycleTests.RegisterKnown(control, session, "rejoin-token");
        var ready = HeadlessConnectionControl.Shared.Observe("rejoin-token", control.Generation,
            new HeadlessConnectionStatus(1, "Connecting", null, null, 1, CloudSaveIsolated: true));
        if (!ready.Accepted || await joining.WaitAsync(TimeSpan.FromSeconds(2)) is null)
            throw new Exception("Rejoin test seat did not become ready.");

        manager.PrepareForNextGame();
        HeadlessConnectionControl.Shared.Observe("rejoin-token", control.Generation,
            new HeadlessConnectionStatus(2, "standby", null, null, 0, CloudSaveIsolated: true, Standby: true));
        await Task.Delay(400);
        if (process.HasExited) throw new Exception("A healthy standby seat was stopped by the host monitor.");
        if (manager.RequestRejoinInstances() != 1)
            throw new Exception("The next lobby did not request a rejoin for the retained instance.");
        var requested = HeadlessConnectionControl.Shared.Snapshot(control.Slot, control.Generation);
        if (requested?.RejoinGeneration is null or <= 0)
            throw new Exception("The retained instance did not receive a rejoin generation.");
        manager.StopAllInstances();
    }

    private static async Task StopsOnlyTheSelectedInstanceAsync()
    {
        var processes = new List<Process>();
        var evicted = new List<ulong>();
        using var manager = new HeadlessClientManager(_ =>
        {
            var process = new Process(9200 + processes.Count);
            processes.Add(process);
            return process;
        }, (_, _) => Task.FromResult(true), evictStalePeer: evicted.Add, registerProcessExit: false);

        if (await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alice", default) != 13357
            || await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default) != 13367)
            throw new Exception("Individual-stop test could not launch both seats.");

        var instances = manager.DescribeLiveInstances();
        if (instances.Count != 2
            || instances[0] is not { NetId: 1002, Slot: 2, Name: "Alice", Prewarmed: false }
            || instances[1] is not { NetId: 1003, Slot: 3, Name: "Bob", Prewarmed: false })
            throw new Exception("Live instance snapshot did not identify both seats by stable netId and name.");

        if (!manager.StopInstance(1002) || !processes[0].HasExited || processes[1].HasExited
            || manager.CountLiveSeatProcesses() != 1 || manager.HasNameClaim("Alice")
            || !manager.HasNameClaim("Bob") || manager.NetIdForClaimedName("Bob") != 1003
            || manager.DescribeLiveInstances() is not [{ NetId: 1003, Name: "Bob" }]
            || evicted.Count != 1 || evicted[0] != 1002)
            throw new Exception("Individual stop affected another seat, retained the stopped claim, or evicted the wrong peer.");

        if (manager.StopInstance(1002) || manager.CountLiveSeatProcesses() != 1
            || !manager.StopInstance(1003) || manager.CountLiveSeatProcesses() != 0
            || manager.DescribeLiveInstances().Count != 0 || manager.HasNameClaim("Bob"))
            throw new Exception("Repeated individual shutdown was not isolated to its stable netId.");
    }

    private static async Task StopsSelectedPrewarmedInstanceAsync()
    {
        var processes = new List<Process>();
        using var manager = new HeadlessClientManager(_ =>
        {
            var process = new Process(9300 + processes.Count);
            processes.Add(process);
            return process;
        }, (_, _) => Task.FromResult(true), registerProcessExit: false);

        if (!await manager.PrewarmNextSeatAsync(name: "Keep"))
            throw new Exception("Individual-stop prewarm test could not launch its seat.");
        var instance = manager.DescribeLiveInstances().Single();
        if (instance is not { NetId: 1002, Slot: 2, Name: "Keep", Prewarmed: true }
            || !manager.StopInstance(instance.NetId) || !processes[0].HasExited
            || manager.CountLiveSeatProcesses() != 0 || manager.HasNameClaim("Keep")
            || !await manager.PrewarmNextSeatAsync(name: "Keep"))
            throw new Exception("Stopping one prewarmed instance did not release its exact process and name.");
        manager.StopAllInstances();
    }

    private static async Task PrewarmsMultipleInstancesConcurrentlyAsync()
    {
        var launches = 0;
        var readinessCalls = 0;
        var releaseReadiness = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HeadlessClientManager(_ => new Process(9400 + Interlocked.Increment(ref launches)),
            async (_, token) =>
            {
                if (Interlocked.Increment(ref readinessCalls) == 2) releaseReadiness.TrySetResult();
                await releaseReadiness.Task.WaitAsync(token);
                return true;
            }, registerProcessExit: false);

        var first = manager.PrewarmNextSeatAsync(name: "Concurrent A");
        var second = manager.PrewarmNextSeatAsync(name: "Concurrent B");
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

        if (!first.Result || !second.Result || launches != 2 || manager.PrewarmedCount != 2
            || manager.CountLiveSeatProcesses() != 2
            || manager.DescribeLiveInstances().Select(instance => instance.Slot).SequenceEqual([2, 3]) is false)
        {
            throw new Exception("Concurrent prewarms did not allocate two independent live seats.");
        }
        manager.StopAllInstances();
    }
    private sealed class Process(int id) : IHeadlessProcess
    {
        public int Id => id;
        public bool HasExited { get; private set; }
        public int ExitCode => 0;
        public bool RequestGracefulStop() { HasExited = true; return true; }
        public void Kill() => HasExited = true;
        public void Dispose() { }
    }
}
