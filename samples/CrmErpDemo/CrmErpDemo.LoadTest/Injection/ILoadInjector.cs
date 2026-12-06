using CrmErpDemo.LoadTest.Engine;

namespace CrmErpDemo.LoadTest.Injection;

/// <summary>
/// Sends one unit of load per <see cref="SendSlot"/>: a request to crm-api on the <c>roundtrip</c>
/// path, a published message on the <c>pipeline</c> path. Every unit and its outcome goes into the
/// run's <see cref="RequestLog"/>.
/// </summary>
internal interface ILoadInjector : IDisposable
{
    /// <summary>Starts the unit for <paramref name="slot"/> and returns without waiting for it.</summary>
    Task Fire(SendSlot slot, CancellationToken cancellationToken);
}

/// <summary>
/// Sends units that share a key one after another, in the order they were fired, while units with
/// different keys go out side by side. A hot session needs it: two publishes for one session sent
/// at the same time may reach the broker in either order, and the run would then report the tool's
/// own race as lost ordering.
/// </summary>
internal sealed class KeyedSendOrder
{
    private readonly Dictionary<string, Task> _tails = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs <paramref name="send"/> once every earlier unit of <paramref name="key"/> has finished,
    /// whether it succeeded or not. Call it from the scheduler's thread, so units queue in fire order.
    /// The wait has no limit of its own: <paramref name="send"/> must check its unit's deadline when
    /// it starts, so a unit that waited too long gives up at once and the queue behind it moves on.
    /// </summary>
    public Task Enqueue(string key, Func<Task> send)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(send);
        lock (_tails)
        {
            var previous = _tails.TryGetValue(key, out var tail) ? tail : Task.CompletedTask;
            var next = RunAfter(previous, send);
            _tails[key] = next;
            return next;
        }
    }

    private static async Task RunAfter(Task previous, Func<Task> send)
    {
        // The earlier unit records its own failure; this one still goes out.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await send();
    }
}
