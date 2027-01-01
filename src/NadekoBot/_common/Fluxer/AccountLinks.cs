using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;

namespace NadekoBot.Common.Fluxer;

/// <summary>
/// The members with an account on both platforms, in memory. The translator reads it for each id,
/// so the bot sees a linked member with the Discord id on both sides.
/// </summary>
public sealed class AccountLinks : INService
{
    private readonly ConcurrentDictionary<ulong, ulong> _toDiscord = [];
    private readonly ConcurrentDictionary<ulong, ulong> _toFluxer = [];

    /// <summary>Discord.Net still has the member with the Fluxer id in its cache at this time.</summary>
    public event Action? Added;

    public async Task LoadAsync(DbService db)
    {
        await using var ctx = db.GetDbContext();
        var links = await ctx.GetTable<LinkedAccount>().ToListAsyncLinqToDB();
        foreach (var link in links)
            SetInternal(link.FluxerUserId, link.DiscordUserId);
    }

    public void Add(ulong fluxerId, ulong discordId)
    {
        SetInternal(fluxerId, discordId);
        Added?.Invoke();
    }

    private void SetInternal(ulong fluxerId, ulong discordId)
    {
        _toFluxer[discordId] = fluxerId;
        _toDiscord[fluxerId] = discordId;
    }

    /// <summary>The Discord id of a linked Fluxer id. Each other id stays as it is.</summary>
    public ulong ToBot(ulong id)
        => _toDiscord.GetValueOrDefault(id, id);

    /// <summary>The Fluxer id, with the prefix, of a linked Discord id. Each other id stays as it is.</summary>
    public ulong ToFluxer(ulong id)
        => _toFluxer.GetValueOrDefault(id, id);

    public bool IsLinkedDiscordId(ulong id)
        => _toFluxer.ContainsKey(id);

    public bool IsLinked(ulong id)
        => _toFluxer.ContainsKey(id) || _toDiscord.ContainsKey(id);

    /// <summary>The id which the member has on the platform of the server, as the platform writes it.</summary>
    public ulong GetShownId(IUser user)
        => user is IGuildUser member && FluxerIdMap.IsFluxer(member.GuildId)
            ? FluxerIdMap.WithoutPrefix(ToFluxer(user.Id))
            : user.Id;

    /// <summary>The date of the account which is in the server. A linked member has the Discord id on both platforms.</summary>
    public DateTimeOffset GetCreationDate(IUser user)
        => SnowflakeUtils.FromSnowflake(FluxerIdMap.WithoutPrefix(GetShownId(user)));
}
