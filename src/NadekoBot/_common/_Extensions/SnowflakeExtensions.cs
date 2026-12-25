namespace NadekoBot.Extensions;

public static class SnowflakeExtensions
{
    /// <summary>The creation date from the id. CreatedAt of Discord.Net is 34 years wrong for a Fluxer id.</summary>
    public static DateTimeOffset GetCreationDate(this IEntity<ulong> entity)
        => SnowflakeUtils.FromSnowflake(FluxerIdMap.WithoutPrefix(entity.Id));
}
