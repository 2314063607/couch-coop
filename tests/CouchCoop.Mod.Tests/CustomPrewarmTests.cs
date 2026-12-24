using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Contracts;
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
        await PreparesAnonymousPoolForTotalCountAndHidesFromRosterAsync();
        await ClaimsByNameDeduplicatesAndSharesConcurrentlyAsync();
        await ShrinksOnlyUnclaimedAnonymousPrewarmsAsync();
        await ExhaustsPoolWithoutPlaceholderResidueAsync();
    }

    private static async Task PreparesAnonymousPoolForTotalCountAndHidesFromRosterAsync()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => new Process(9500 + ++launches),
            (_, _) => Task.FromResult(true), maxSeatsProbe: () => 7, registerProcessExit: false);
        if (manager.MaxPrewarmTotalPlayers != 8) throw new Exception("Max total players did not follow the lobby cap.");

        var count = await manager.SetAnonymousPrewarmForTotalPlayersAsync(4);
        if (count != 3 || manager.AnonymousPrewarmedCount != 3 || manager.PrewarmedCount != 3 || launches != 3)
            throw new Exception("Total count N=4 did not prepare exactly N-1 anonymous instances.");
        if (manager.DescribeLiveInstances().Any(instance => instance.Name is not null || !instance.Prewarmed))
            throw new Exception("Anonymous prewarmed instances were given a name or wrong flag.");
        if (await manager.SetAnonymousPrewarmForTotalPlayersAsync(4) != 3 || launches != 3)
            throw new Exception("Repeating the same total count launched duplicate instances.");
        if (await manager.SetAnonymousPrewarmForTotalPlayersAsync(99) != 7 || launches != 7)
            throw new Exception("Oversized total count did not clamp to the lobby's maximum.");

        // Prewarmed peers join the ENet lobby immediately; simulate those peers in the game roster and verify the
        // browser roster projection omits every unclaimed anonymous placeholder while keeping the host row.
        var lobbySeats = new List<RosterLobbySeat> { new("p:1", "Host", null, true) };
        for (var slot = 2; slot <= 8; slot++)
            lobbySeats.Add(new RosterLobbySeat($"p:{1000 + slot}", (1000 + slot).ToString(), null, true));
        var facts = new RosterFacts("screens/character_select_screen",
            new RosterLobby("host", "p:1", false, lobbySeats, []), null);
        var directory = new MirrorSeatDirectory(manager.DescribeSeats);
        var beforeClaim = BrowserAssignmentClassifier.Classify(
            facts, new BrowserSessionRegistry(), requestedName: null, handle: null, seats: directory, maxCouchSeats: 7);
        if (beforeClaim.Players.Any(player => player.PlayerId != "p:1"))
            throw new Exception("Browser roster still showed unclaimed prewarmed instances as players or seats.");

        var launchesBeforeClaim = launches;
        var alicePort = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alice", default);
        if (alicePort != 13357 || manager.PrewarmedCount != 6 || manager.AnonymousPrewarmedCount != 6
            || launches != launchesBeforeClaim || manager.NetIdForClaimedName("Alice") != 1002)
            throw new Exception("Browser name join did not claim and bind an anonymous prewarmed instance.");
        var afterClaim = BrowserAssignmentClassifier.Classify(
            facts, new BrowserSessionRegistry(), requestedName: null, handle: null, seats: directory, maxCouchSeats: 7);
        if (!afterClaim.Players.Any(player => player.PlayerId == "p:1002")
            || afterClaim.Players.Count(player => player.PlayerId != "p:1") != 1)
            throw new Exception("Claimed instance did not become visible while other placeholders stayed hidden.");
        manager.StopAllInstances();
    }

    private static async Task ClaimsByNameDeduplicatesAndSharesConcurrentlyAsync()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => new Process(9600 + ++launches),
            (_, _) => Task.FromResult(true), maxSeatsProbe: () => 7, registerProcessExit: false);
        await manager.SetAnonymousPrewarmForTotalPlayersAsync(4); // 3 anonymous on slots 2, 3, 4
        var aliceA = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Alice", default);
        var launchesAfterAlice = launches;
        var aliceB = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "  ALICE  ", default);
        if (aliceA != aliceB || launches != launchesAfterAlice || manager.PrewarmedCount != 2)
            throw new Exception("Duplicate same-name join consumed another anonymous prewarm.");

        // Two different names concurrently while two anonymous instances remain: each gets its own distinct slot.
        var bobTask = manager.EnsureHeadlessAsync(Guid.NewGuid(), "Bob", default);
        var carolTask = manager.EnsureHeadlessAsync(Guid.NewGuid(), "Carol", default);
        await Task.WhenAll(bobTask, carolTask);
        if (bobTask.Result is null || carolTask.Result is null || bobTask.Result == carolTask.Result
            || bobTask.Result == aliceA || launches != launchesAfterAlice || manager.PrewarmedCount != 0
            || manager.AnonymousPrewarmedCount != 0)
            throw new Exception("Concurrent distinct-name claims did not each take a separate anonymous instance.");

        // Pool now exhausted: a new name spawns a fresh instance on a free slot without touching existing claims.
        var danPort = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Dan", default);
        if (danPort is null || danPort == aliceA || danPort == bobTask.Result || danPort == carolTask.Result
            || launches != launchesAfterAlice + 1 || manager.PrewarmedCount != 0)
            throw new Exception("Pool exhaustion failed to launch a clean new instance for a new name.");
        manager.StopAllInstances();
    }

    private static async Task ShrinksOnlyUnclaimedAnonymousPrewarmsAsync()
    {
        var launches = 0;
        var processes = new List<Process>();
        using var manager = new HeadlessClientManager(_ =>
        {
            var process = new Process(9700 + ++launches);
            processes.Add(process);
            return process;
        }, (_, _) => Task.FromResult(true), maxSeatsProbe: () => 7, registerProcessExit: false);
        await manager.SetAnonymousPrewarmForTotalPlayersAsync(5); // 4 anonymous
        await manager.EnsureHeadlessAsync(Guid.NewGuid(), "Keep", default); // claims one
        if (!await manager.PrewarmNextSeatAsync(name: "Reserved")) throw new Exception("Named prewarm failed.");
        var namedReserved = manager.DescribeLiveInstances().Single(instance => instance.Name == "Reserved");

        var keepNetId = manager.NetIdForClaimedName("Keep");
        var count = await manager.SetAnonymousPrewarmForTotalPlayersAsync(2); // wants 1 anonymous
        if (count != 1 || manager.AnonymousPrewarmedCount != 1 || manager.PrewarmedCount != 2
            || manager.CountLiveSeatProcesses() != 3 || keepNetId is null || manager.NetIdForClaimedName("Keep") != keepNetId
            || manager.DescribeLiveInstances().Count(instance => instance.NetId == keepNetId || instance.NetId == namedReserved.NetId) != 2
            || !manager.HasNameClaim("Keep") || !manager.HasNameClaim("Reserved"))
            throw new Exception("Shrinking the total closed a claimed or named instance, or left wrong anonymous count.");
        var exitedCount = processes.Count(process => process.HasExited);
        if (exitedCount != 2) throw new Exception("Shrinking from 4 to 1 anonymous did not close exactly 3 - 1 extras.");

        if (await manager.SetAnonymousPrewarmForTotalPlayersAsync(1) != 0
            || manager.AnonymousPrewarmedCount != 0 || manager.PrewarmedCount != 1
            || manager.CountLiveSeatProcesses() != 2 || !manager.HasNameClaim("Keep") || !manager.HasNameClaim("Reserved"))
            throw new Exception("Setting total to 1 did not leave only claimed and named instances running.");
        manager.StopAllInstances();
    }

    private static async Task ExhaustsPoolWithoutPlaceholderResidueAsync()
    {
        var launches = 0;
        using var manager = new HeadlessClientManager(_ => new Process(9800 + ++launches),
            (_, _) => Task.FromResult(true), registerProcessExit: false); // stock 3 couch slots (slots 2..4)
        if (manager.MaxPrewarmTotalPlayers != 4) throw new Exception("Default stock cap should allow total 4.");
        if (await manager.SetAnonymousPrewarmForTotalPlayersAsync(4) != 3 || launches != 3)
            throw new Exception("Stock-cap prewarm N-1 failed.");

        var pA = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "A", default);
        var pB = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "B", default);
        var pC = await manager.EnsureHeadlessAsync(Guid.NewGuid(), "C", default);
        if (manager.PrewarmedCount != 0 || manager.AnonymousPrewarmedCount != 0
            || pA is null || pB is null || pC is null || pA == pB || pB == pC || pA == pC)
            throw new Exception("Three names did not drain the three anonymous prewarms cleanly.");

        // Pool AND all capped slots are now occupied: a fourth new name is refused without a new launch or claim.
        var fourth = Guid.NewGuid();
        if (await manager.EnsureHeadlessAsync(fourth, "D", default) is not null
            || launches != 3 || manager.HasNameClaim("D") || manager.CountLiveSeatProcesses() != 3)
            throw new Exception("Full-slot pool exhaustion left a partial claim or launched beyond cap.");
        if (manager.Release(fourth) is not null || manager.CountLiveSeatProcesses() != 3)
            throw new Exception("Unbound failed join left a session-to-slot binding behind.");

        // Existing claims still reuse their exact seats after pool exhaustion, with no extra launches.
        if (await manager.EnsureHeadlessAsync(Guid.NewGuid(), "a", default) != pA || launches != 3)
            throw new Exception("Existing claim did not survive pool exhaustion.");
        manager.StopAllInstances();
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
