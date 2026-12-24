#nullable disable
using System.Collections.Frozen;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Administration;

public enum ProtectionType
{
    Raiding,
    Spamming,
    Alting
}

public class AntiRaidStats
{
    private readonly Lock _lock = new();
    private readonly HashSet<IGuildUser> _recentJoins = [];

    public AntiRaidSetting AntiRaidSettings { get; set; }

    // Null when the user already waits, the whole wave when this join completes one, otherwise empty.
    public IGuildUser[] AddJoin(IGuildUser user)
    {
        lock (_lock)
        {
            if (!_recentJoins.Add(user))
                return null;

            if (_recentJoins.Count < AntiRaidSettings.UserThreshold)
                return [];

            var wave = _recentJoins.ToArray();
            _recentJoins.Clear();
            return wave;
        }
    }

    public void ExpireJoin(IGuildUser user)
    {
        lock (_lock)
            _recentJoins.Remove(user);
    }
}

public class AntiSpamStats
{
    public AntiSpamSetting AntiSpamSettings { get; set; }
    public ConcurrentDictionary<ulong, UserSpamStats> UserStats { get; set; } = new();
    public FrozenSet<ulong> IgnoredChannelIds { get; set; } = FrozenSet<ulong>.Empty;
}

public class AntiAltStats
{
    public PunishmentAction Action
        => _setting.Action;

    public int ActionDurationMinutes
        => _setting.ActionDurationMinutes;

    public ulong? RoleId
        => _setting.RoleId;

    public TimeSpan MinAge
        => _setting.MinAge;

    public int Counter
        => counter;

    private readonly AntiAltSetting _setting;

    private int counter;

    public AntiAltStats(AntiAltSetting setting)
        => _setting = setting;

    public void Increment()
        => Interlocked.Increment(ref counter);
}