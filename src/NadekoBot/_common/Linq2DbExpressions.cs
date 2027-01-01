using System.Linq.Expressions;

namespace NadekoBot.Common;

public static class Queries
{
    private const ulong SHARD_DIVISOR = 4194304;

    /// <summary>
    /// Builds a WHERE predicate that filters rows to the given shard.
    /// totalShards and shardId are inlined as SQL literals (not bind parameters)
    /// so that SQLite's query planner can match expression indexes on
    /// (GuildId / 4194304 % N).
    /// </summary>
    public static Expression<Func<T, bool>> GuildOnShard<T>(
        Expression<Func<T, ulong>> guildIdSelector,
        int totalShards,
        int shardId)
    {
        var onPlatform = OnPlatform(guildIdSelector, totalShards == FluxerCreds.FLUXER_SHARDS);

        // One connection serves all Fluxer servers.
        if (totalShards == FluxerCreds.FLUXER_SHARDS)
            return onPlatform;

        var param = guildIdSelector.Parameters[0];
        var guildId = guildIdSelector.Body;

        // guildId / 4194304 % <totalShards> == <shardId>
        var expr = Expression.Equal(
            Expression.Modulo(
                Expression.Divide(guildId, Expression.Constant(SHARD_DIVISOR)),
                Expression.Constant((ulong)totalShards)),
            Expression.Constant((ulong)shardId));

        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(expr, onPlatform.Body), param);
    }

    /// <summary>The same check for an id in memory.</summary>
    public static bool IsOnShard(ulong guildId, int totalShards, int shardId)
        => totalShards == FluxerCreds.FLUXER_SHARDS
            ? FluxerIdMap.IsFluxer(guildId)
            : !FluxerIdMap.IsFluxer(guildId) && (int)((guildId >> 22) % (ulong)totalShards) == shardId;

    /// <summary>Filters rows by the platform of a server or channel id.</summary>
    public static Expression<Func<T, bool>> OnPlatform<T>(Expression<Func<T, ulong>> idSelector, bool isFluxer)
    {
        var prefix = Expression.Constant(FluxerIdMap.PREFIX);

        // A plain comparison here makes SQLite leave the shard index for a range scan, when the database has statistics.
        var body = isFluxer
            ? Expression.GreaterThanOrEqual(idSelector.Body, prefix)
            : Expression.Equal(Expression.Divide(idSelector.Body, prefix), Expression.Constant(0UL));

        return Expression.Lambda<Func<T, bool>>(body, idSelector.Parameters[0]);
    }
}