using System.Collections.Concurrent;
using CouchCoop.Mod.Server;

internal static class SingleFlightTasksTests
{
    internal static async Task RunAsync()
    {
        var flights = new ConcurrentDictionary<string, TaskCompletionSource<string>>(StringComparer.Ordinal);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<string> Produce() { calls++; return gate.Task.ContinueWith(_ => "baked"); }

        using var firstCts = new CancellationTokenSource();
        var a = SingleFlightTasks.RunAsync(flights, "k", () => Produce(), firstCts.Token);
        var b = SingleFlightTasks.RunAsync(flights, "k", () => Produce(), CancellationToken.None);
        firstCts.Cancel();
        try { await a; throw new Exception("cancelled waiter did not cancel"); }
        catch (OperationCanceledException) { }
        Assert(!b.IsCompleted && calls == 1, "first waiter cancel must not abort the shared producer");

        var c = SingleFlightTasks.RunAsync(flights, "k", () => Produce(), CancellationToken.None);
        Assert(calls == 1, "a later waiter while the first cancelled must join the existing flight, not start a duplicate");
        gate.SetResult(true);
        Assert(await b == "baked" && await c == "baked", "remaining waiters receive the shared result");
        Assert(SpinWait.SpinUntil(() => flights.Count == 0, TimeSpan.FromSeconds(5)), "finished flight leaves the dictionary");

        var sync = await SingleFlightTasks.RunAsync(flights, "sync", () => Task.FromResult("now"), CancellationToken.None);
        Assert(sync == "now" && flights.Count == 0, "synchronously completed flight cannot orphan its dictionary entry");

        var attempts = 0;
        async Task<string> Flaky()
        {
            if (++attempts == 1) throw new InvalidOperationException("boom");
            return await Task.FromResult("recovered");
        }
        try { await SingleFlightTasks.RunAsync(flights, "retry", Flaky, CancellationToken.None); throw new Exception("expected fault"); }
        catch (InvalidOperationException) { }
        Assert(flights.Count == 0, "faulted flight is removed from dictionary");
        Assert(await SingleFlightTasks.RunAsync(flights, "retry", Flaky, CancellationToken.None) == "recovered"
            && attempts == 2, "next request after a fault can retry cleanly");
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new Exception("SingleFlightTasksTests failed: " + label);
    }
}
