namespace NadekoBot.Common.Fluxer;

/// <summary>
/// The events of the program, as the Fluxer side gets them. The publisher does not wait for the requests of a handler,
/// so a slow Fluxer does not hold up the Discord side.
/// </summary>
public sealed class FluxerPubSub(IPubSub main) : IPubSub
{
    public const int MAX_WAITING = 100;

    public Task Pub<TData>(in TypedKey<TData> key, TData data)
        where TData : notnull
        => main.Pub(key, data);

    public Task Sub<TData>(in TypedKey<TData> key, Func<TData, ValueTask> action)
        where TData : notnull
        => main.Sub(key, new Subscription<TData>(key.Key, action).Receive);

    // An event starts at once when no other one runs. A handler which waits for nothing, for example the one of the settings,
    // has thus finished when Pub returns, and two changes in a row cannot overwrite each other.
    private sealed class Subscription<TData>(string key, Func<TData, ValueTask> action)
    {
        private readonly QueueDropWarning _dropWarning = new($"Fluxer {key}");
        private readonly Queue<TData> _waiting = [];
        private readonly Lock _lock = new();
        private bool _isRunning;

        // Without it, the log shows the errors of the handler as errors of the Discord side.
        private readonly ExecutionContext? _context = ExecutionContext.Capture();

        public ValueTask Receive(TData data)
        {
            lock (_lock)
            {
                if (_isRunning)
                {
                    if (_waiting.Count >= MAX_WAITING)
                    {
                        _waiting.Dequeue();
                        _dropWarning.Dropped();
                    }

                    _waiting.Enqueue(data);
                    return default;
                }

                _isRunning = true;
            }

            if (_context is null)
                _ = RunAsync(data);
            else
                ExecutionContext.Run(_context, _ => _ = RunAsync(data), null);

            return default;
        }

        private async Task RunAsync(TData data)
        {
            while (true)
            {
                try
                {
                    await action(data);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error handling the event {EventName} on Fluxer", key);
                }

                lock (_lock)
                {
                    if (!_waiting.TryDequeue(out var next))
                    {
                        _isRunning = false;
                        return;
                    }

                    data = next;
                }
            }
        }
    }
}
