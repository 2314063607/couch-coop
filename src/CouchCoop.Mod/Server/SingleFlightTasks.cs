using System.Collections.Concurrent;

namespace CouchCoop.Mod.Server;

// One shared producer task per key. Callers cancelling their own wait never remove or abort the shared task;
// insertion (GetOrAdd) strictly precedes the producer wrapper, and its finally removes only its own instance.
internal static class SingleFlightTasks
{
    public static Task<TResult> RunAsync<TKey, TResult>(
        ConcurrentDictionary<TKey, TaskCompletionSource<TResult>> flights,
        TKey key,
        Func<Task<TResult>> producer,
        CancellationToken cancellationToken)
        where TKey : notnull
    {
        var mine = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = flights.GetOrAdd(key, mine);
        if (ReferenceEquals(shared, mine))
        {
            _ = ProduceAsync(flights, key, mine, producer);
        }

        return shared.Task.WaitAsync(cancellationToken);
    }

    private static async Task ProduceAsync<TKey, TResult>(
        ConcurrentDictionary<TKey, TaskCompletionSource<TResult>> flights,
        TKey key,
        TaskCompletionSource<TResult> completion,
        Func<Task<TResult>> producer)
        where TKey : notnull
    {
        try
        {
            completion.TrySetResult(await producer().ConfigureAwait(false));
        }
        catch (OperationCanceledException exception)
        {
            completion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
        finally
        {
            ((ICollection<KeyValuePair<TKey, TaskCompletionSource<TResult>>>)flights)
                .Remove(new KeyValuePair<TKey, TaskCompletionSource<TResult>>(key, completion));
        }
    }
}
