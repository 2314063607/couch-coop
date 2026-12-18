using CouchCoop.Mod.Session;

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
