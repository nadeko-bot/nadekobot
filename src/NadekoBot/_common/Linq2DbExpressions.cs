using System.Linq.Expressions;

namespace NadekoBot.Common;

public static class Queries
{
    private const ulong SHARD_DIVISOR = 4194304;

    /// <summary>
    /// Builds a WHERE predicate that filters rows to the servers of the given shard and platform.
    /// The numbers are inlined as SQL literals (not bind parameters)
    /// so that SQLite's query planner can match expression indexes on
    /// (GuildId / 4194304 % N).
    /// </summary>
    public static Expression<Func<T, bool>> GuildOnShard<T>(
        Expression<Func<T, ulong>> guildIdSelector,
        ShardData shard)
    {
        var onPlatform = OnPlatform(guildIdSelector, shard);

        // One connection serves all Fluxer servers.
        if (shard.IsFluxer)
            return onPlatform;

        // guildId / 4194304 % <totalShards> == <shardId>
        var onShard = Expression.Equal(
            Expression.Modulo(
                Expression.Divide(guildIdSelector.Body, Expression.Constant(SHARD_DIVISOR)),
                Expression.Constant((ulong)shard.TotalShards)),
            Expression.Constant((ulong)shard.ShardId));

        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(onShard, onPlatform.Body), guildIdSelector.Parameters[0]);
    }

    /// <summary>Filters rows by the platform of a server, channel or user id.</summary>
    public static Expression<Func<T, bool>> OnPlatform<T>(Expression<Func<T, ulong>> idSelector, ShardData shard)
    {
        var prefix = Expression.Constant(FluxerIdMap.PREFIX);
        var body = shard.IsFluxer
            ? Expression.GreaterThanOrEqual(idSelector.Body, prefix)
            : Expression.LessThan(idSelector.Body, prefix);

        return Expression.Lambda<Func<T, bool>>(body, idSelector.Parameters[0]);
    }
}
