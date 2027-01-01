#nullable disable
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;
using Newtonsoft.Json;
using System.Globalization;

namespace NadekoBot.Services;

public class Localization : ILocalization, IReadyExecutor, INService
{
    private ConcurrentDictionary<ulong, CultureInfo> _guildCultureInfos = [];

    public IDictionary<ulong, CultureInfo> GuildCultureInfos
        => _guildCultureInfos;

    public CultureInfo DefaultCultureInfo
        => _bss.Data.DefaultLocale;

    private readonly BotConfigService _bss;
    private readonly DbService _db;
    private readonly ShardData _shardData;

    public Localization(BotConfigService bss, DbService db, ShardData shardData)
    {
        _bss = bss;
        _db = db;
        _shardData = shardData;
    }

    public void SetGuildCulture(IGuild guild, CultureInfo ci)
        => SetGuildCulture(guild.Id, ci);

    public void SetGuildCulture(ulong guildId, CultureInfo ci)
    {
        if (ci.Name == _bss.Data.DefaultLocale.Name)
        {
            RemoveGuildCulture(guildId);
            return;
        }

        using (var uow = _db.GetDbContext())
        {
            var gc = uow.GuildConfigsForId(guildId);
            gc.Locale = ci.Name;
            uow.SaveChanges();
        }

        _guildCultureInfos.AddOrUpdate(guildId, ci, (_, _) => ci);
    }

    public void RemoveGuildCulture(IGuild guild)
        => RemoveGuildCulture(guild.Id);

    public void RemoveGuildCulture(ulong guildId)
    {
        if (!_guildCultureInfos.ContainsKey(guildId))
            return;

        using (var uow = _db.GetDbContext())
        {
            var gc = uow.GuildConfigsForId(guildId, set => set);
            gc.Locale = null;
            uow.SaveChanges();
        }

        _guildCultureInfos.TryRemove(guildId, out _);
    }

    public void SetDefaultCulture(CultureInfo ci)
        => _bss.ModifyConfig(bs =>
        {
            bs.DefaultLocale = ci;
        });

    public void ResetDefaultCulture()
        => SetDefaultCulture(CultureInfo.CurrentCulture);

    public CultureInfo GetCultureInfo(IGuild guild)
        => GetCultureInfo(guild?.Id);

    public CultureInfo GetCultureInfo(ulong? guildId)
    {
        if (guildId is null || !GuildCultureInfos.TryGetValue(guildId.Value, out var info) || info is null)
            return _bss.Data.DefaultLocale;

        return info;
    }

    public async Task OnReadyAsync()
    {
        await using var uow = _db.GetDbContext();

        var cultureInfoNames = await uow.GuildConfigs
                                        .Where(Queries.GuildOnShard<GuildConfig>(x => x.GuildId,
                                            _shardData.TotalShards,
                                            _shardData.ShardId))
                                        .ToListAsyncLinqToDB();

        _guildCultureInfos = cultureInfoNames
                             .ToDictionary(x => x.GuildId,
                                 x =>
                                 {
                                     CultureInfo cultureInfo = null;
                                     try
                                     {
                                         if (x.Locale is null)
                                             return null;

                                         cultureInfo = new(x.Locale);
                                     }
                                     catch { }

                                     return cultureInfo;
                                 })
                             .Where(x => x.Value is not null)
                             .ToConcurrent();
    }
}