namespace NadekoBot.Extensions;

public static class SnowflakeExtensions
{
    /// <summary>The creation date from the id. CreatedAt of Discord.Net is 34 years wrong for a Fluxer id.</summary>
    public static DateTimeOffset GetCreationDate(this IEntity<ulong> entity)
        => SnowflakeUtils.FromSnowflake(FluxerIdMap.WithoutPrefix(entity.Id));

    /// <summary>The date of the account which is in the server. A linked member has the Discord id on both platforms.</summary>
    public static DateTimeOffset GetCreationDate(this IUser user)
        => SnowflakeUtils.FromSnowflake(FluxerIdMap.WithoutPrefix(FluxerLinks.GetShownId(user)));
}
