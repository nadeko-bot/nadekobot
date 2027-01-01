using System.Threading.Channels;

namespace NadekoBot.Modules.Utility;

public readonly record struct GiveawayReaction(bool Joined, ulong MessageId, ulong UserId, string UserName);

public sealed class GiveawayReactionQueue
{
    // 100 reactions a second for 50 seconds, longer than the 30 s that a write waits for a busy database
    private const int QUEUE_CAPACITY = 5_000;

    private const int BATCH_SIZE = 500;

    private static readonly QueueDropWarning _queueDropWarning = new("giveaway reaction");

    // the shards share one database writer, so a shard writes at most once a second
    private static readonly TimeSpan _writePause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyCollection<GiveawayReaction>, Task> _save;
    private readonly Channel<GiveawayReaction> _queue;

    // held from the read of the queue to the save, so a flush also waits for the reactions that the worker took
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    // only the newest reaction of a member counts, and a failed batch stays here for the next try
    private readonly Dictionary<(ulong MessageId, ulong UserId), GiveawayReaction> _batch = new();

    public GiveawayReactionQueue(Func<IReadOnlyCollection<GiveawayReaction>, Task> save)
    {
        _save = save;

        // a member's newest reaction is the latest choice, so a full queue drops the oldest one
        _queue = Channel.CreateBounded<GiveawayReaction>(
            new BoundedChannelOptions(QUEUE_CAPACITY)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = false
            },
            static _ => _queueDropWarning.Dropped());
    }

    public void Start()
        => _ = Task.Run(WorkerLoopAsync);

    public void Enqueue(GiveawayReaction reaction)
        => _queue.Writer.TryWrite(reaction);

    /// <summary>
    /// Saves the reactions that are in the queue now. False if they are not all saved within the time limit.
    /// </summary>
    public async Task<bool> FlushAsync(TimeSpan limit)
    {
        try
        {
            // SQLite blocks the thread while the database is busy, so only another thread can keep the limit
            return await Task.Run(() => SaveQueuedAsync(limit)).WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task WorkerLoopAsync()
    {
        // a failed flush can leave a batch while the queue is empty
        while (_batch.Count > 0 || await _queue.Reader.WaitToReadAsync())
        {
            var saved = await SaveQueuedAsync(_retryDelay);
            await Task.Delay(saved ? _writePause : _retryDelay);
        }
    }

    private async Task<bool> SaveQueuedAsync(TimeSpan lockWait)
    {
        if (!await _saveLock.WaitAsync(lockWait))
            return false;

        try
        {
            // reactions that arrive from now on do not make a giveaway end wait longer
            var left = _queue.Reader.Count;
            do
            {
                while (left > 0 && _batch.Count < BATCH_SIZE && _queue.Reader.TryRead(out var reaction))
                {
                    _batch[(reaction.MessageId, reaction.UserId)] = reaction;
                    left--;
                }

                if (_batch.Count == 0)
                    break;

                await _save(_batch.Values);
                _batch.Clear();
            } while (left > 0);

            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to save {Count} giveaway reactions, they stay for the next try", _batch.Count);
            return false;
        }
        finally
        {
            _saveLock.Release();
        }
    }
}
