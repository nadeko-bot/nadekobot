namespace NadekoBot.Common;

public enum BotPlatform
{
    Discord,
    Fluxer
}

/// <summary>The part of the servers which one side of the program works for.</summary>
/// <param name="RunsBotJobs">True on the one side and shard which does the work for the whole bot, for example a payout.</param>
public sealed record ShardData(int TotalShards, int ShardId, BotPlatform Platform, bool RunsBotJobs)
{
    public ShardData(int totalShards, int shardId)
        : this(totalShards, shardId, BotPlatform.Discord, shardId == 0)
    {
    }

    public bool IsFluxer
        => Platform == BotPlatform.Fluxer;

    /// <summary>True when the server, channel or user is on the platform of this side.</summary>
    public bool Owns(ulong id)
        => FluxerIdMap.IsFluxer(id) == IsFluxer;

    public bool OwnsGuild(ulong guildId)
        => Owns(guildId) && (IsFluxer || (int)((guildId >> 22) % (ulong)TotalShards) == ShardId);
}
