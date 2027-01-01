namespace NadekoBot.Common.Fluxer;

/// <summary>
/// Decides which member lists the bot asks for. Fluxer sends a server with only the bot and the members in voice.
/// The receive loop and the sending side use it at the same time.
/// </summary>
public sealed class FluxerMemberLists(TimeProvider? timeProvider = null)
{
    public const int MAX_SERVER_MEMBERS = 10_000;
    public const int MAX_TOTAL_MEMBERS = 100_000;

    private const int MAX_TRIES = 3;

    // The connection handles no message while it reads members, so large lists do not follow each other at once.
    private const int MAX_MEMBERS_PER_SECOND = 5_000;

    // The servers arrive one after the other, and the small ones must be first.
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    // Fluxer says nothing about some of the requests that it drops.
    public static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(1);

    private static volatile FluxerMemberLists? _used;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<ulong, MemberList> _lists = [];
    private int _keptMembers;
    private TimeSpan _nextList;
    private bool _isPaused;

    // A changed system clock must not stop the requests.
    private TimeSpan Now
        => _time.GetElapsedTime(0);

    public int ServerCount
    {
        get
        {
            lock (_lock)
                return _lists.Count;
        }
    }

    /// <summary>A program has one Fluxer client, so the rest of the bot can ask without it.</summary>
    public static void Use(FluxerMemberLists lists)
        => _used = lists;

    /// <summary>True when the members of the server stay in the cache. Nothing loads them again before the next session.</summary>
    public static bool StaysInCache(ulong guildId)
        => _used?.IsKept(guildId) == true;

    public bool IsKept(ulong guildId)
    {
        lock (_lock)
            return _lists.TryGetValue(guildId, out var list) && list.IsKept;
    }

    /// <summary>Stops the requests until Fluxer accepts the new connection.</summary>
    public void Pause()
    {
        lock (_lock)
            _isPaused = true;
    }

    public void StartSession()
    {
        lock (_lock)
        {
            _lists.Clear();
            _keptMembers = 0;
            _isPaused = false;
        }
    }

    /// <summary>Fluxer does not send the rest of a list after a lost connection, and Discord.Net does not ask again.</summary>
    public void ResumeSession()
    {
        lock (_lock)
        {
            _isPaused = false;
            foreach (var list in _lists.Values)
            {
                if (list.State == ListState.Open)
                    (list.NextTry, list.Tries) = (Now, 0);
            }
        }
    }

    public void AddServer(ulong guildId, int members)
    {
        lock (_lock)
        {
            RemoveInternal(guildId);
            _lists[guildId] = new(members) { NextTry = Now + StartDelay };
        }
    }

    public void RemoveServer(ulong guildId)
    {
        lock (_lock)
            RemoveInternal(guildId);
    }

    /// <summary>Returns false when the same request is already open. Its answer is also the answer to this one.</summary>
    public bool TryOpen(ulong guildId)
    {
        lock (_lock)
        {
            if (!_lists.TryGetValue(guildId, out var list))
                _lists[guildId] = list = new(int.MaxValue);

            list.IsNeeded = true;
            if (list.State == ListState.Open && list.NextTry > Now)
                return false;

            list.Tries = 0;
            OpenInternal(list);
            return true;
        }
    }

    /// <summary>The server to ask for its list now, or null.</summary>
    public ulong? TakeNext()
    {
        lock (_lock)
        {
            var now = Now;
            if (_isPaused || now < _nextList)
                return null;

            (ulong Id, MemberList List)? next = null;
            foreach (var (id, list) in _lists)
            {
                if (list.State != ListState.Done
                    && list.NextTry <= now
                    && list.Tries < MAX_TRIES
                    && (list.IsNeeded || FitsInternal(list))
                    && (next is null || list.Members < next.Value.List.Members))
                    next = (id, list);
            }

            if (next is not { } found)
                return null;

            OpenInternal(found.List);
            _nextList = now + TimeSpan.FromSeconds((double)Math.Min(found.List.Members, MAX_TOTAL_MEMBERS) / MAX_MEMBERS_PER_SECOND);
            return found.Id;
        }
    }

    public void OnPart(ulong guildId, bool isLast)
    {
        lock (_lock)
        {
            if (!_lists.TryGetValue(guildId, out var list))
                return;

            list.NextTry = Now + AnswerTime;
            if (isLast)
                (list.State, list.IsNeeded) = (ListState.Done, false);
        }
    }

    public void OnRefused(ulong guildId, TimeSpan wait)
    {
        lock (_lock)
        {
            if (!_lists.TryGetValue(guildId, out var list))
                return;

            (list.State, list.NextTry, list.Tries) = (ListState.Open, Now + wait, 0);
        }
    }

    private bool FitsInternal(MemberList list)
        => list.IsKept || (list.Members <= MAX_SERVER_MEMBERS && _keptMembers + list.Members <= MAX_TOTAL_MEMBERS);

    private void OpenInternal(MemberList list)
    {
        if (!list.IsKept && FitsInternal(list))
        {
            list.IsKept = true;
            _keptMembers += list.Members;
        }

        list.State = ListState.Open;
        list.NextTry = Now + AnswerTime;
        list.Tries++;
    }

    private void RemoveInternal(ulong guildId)
    {
        if (_lists.Remove(guildId, out var list) && list.IsKept)
            _keptMembers -= list.Members;
    }

    private enum ListState
    {
        Waiting,
        Open,
        Done
    }

    private sealed class MemberList(int members)
    {
        public int Members { get; } = members;
        public ListState State { get; set; }
        public TimeSpan NextTry { get; set; }
        public int Tries { get; set; }
        public bool IsKept { get; set; }

        // The bot asked for this list, so the limits do not apply.
        public bool IsNeeded { get; set; }
    }
}
