namespace NadekoBot.Common.Fluxer;

/// <summary>The settings of creds.yml as the Fluxer side sees them: its own token and owners, and all the rest shared.</summary>
public sealed class FluxerCreds(Creds creds, AccountLinks links, bool sharesCache) : IBotCreds
{
    /// <summary>Takes the place of the number of shards on the Fluxer side, where one connection serves all servers.</summary>
    public const int FLUXER_SHARDS = -1;

    public string Token
        => creds.Fluxer.Token;

    // The bot sees a linked owner with the Discord id, and the file keeps the Fluxer id.
    public ICollection<ulong> OwnerIds
    {
        get => creds.Fluxer.OwnerIds.Select(links.ToBot).ToArray();
        set => creds.Fluxer.OwnerIds = value.Select(links.ToFluxer).ToList();
    }

    public int TotalShards
        => FLUXER_SHARDS;

    // Fluxer has no intents and sends every event.
    public bool UsePrivilegedIntents
        => true;

    public string GoogleApiKey
        => creds.GoogleApiKey;

    public string RapidApiKey
        => creds.RapidApiKey;

    public Creds.DbOptions Db
        => creds.Db;

    public string OsuApiKey
        => creds.OsuApiKey;

    public Creds.PatreonSettings Patreon
        => creds.Patreon;

    public string AiApiKey
        => creds.AiApiKey;

    public RestartConfig RestartCommand
        => creds.RestartCommand;

    // The bot lists know only the Discord bot.
    public Creds.VotesSettings Votes { get; } = new();

    public string BotListToken
        => string.Empty;

    public string RedisOptions
        => creds.RedisOptions;

    public string LocationIqApiKey
        => creds.LocationIqApiKey;

    public string TimezoneDbApiKey
        => creds.TimezoneDbApiKey;

    public string CoinmarketcapApiKey
        => creds.CoinmarketcapApiKey;

    public string TrovoClientId
        => creds.TrovoClientId;

    public string CoordinatorUrl
    {
        get => creds.CoordinatorUrl;
        set => creds.CoordinatorUrl = value;
    }

    public string TwitchClientId
    {
        get => creds.TwitchClientId;
        set => creds.TwitchClientId = value;
    }

    public string TwitchClientSecret
    {
        get => creds.TwitchClientSecret;
        set => creds.TwitchClientSecret = value;
    }

    // The cache of the Discord side replaces the own one (see FluxerSide), so a connection to Redis would be for nothing.
    public BotCacheImplemenation BotCache
    {
        get => sharesCache ? BotCacheImplemenation.Memory : creds.BotCache;
        set => creds.BotCache = value;
    }

    public SeqConfig Seq
    {
        get => creds.Seq;
        set => creds.Seq = value;
    }

    public string SteamApiKey
        => creds.SteamApiKey;

    public string BraveSearchApiKey
        => creds.BraveSearchApiKey;

    public string DeepSeekApiKey
        => creds.DeepSeekApiKey;

    public string ExaApiKey
        => creds.ExaApiKey;

    public string OmdbApiKey
        => creds.OmdbApiKey;
}

public static class PlatformCredsExtensions
{
    public static bool IsFluxer(this IBotCreds creds)
        => creds.TotalShards == FluxerCreds.FLUXER_SHARDS;

    /// <summary>True when the server, channel or user is on the platform of these settings.</summary>
    public static bool Owns(this IBotCreds creds, ulong id)
        => FluxerIdMap.IsFluxer(id) == creds.IsFluxer();
}

public sealed class FluxerCredsProvider(BotCredsProvider inner, AccountLinks links, bool sharesCache) : IBotCredsProvider
{
    private readonly FluxerCreds _creds = new(inner.AllCreds, links, sharesCache);

    public void Reload()
        => inner.Reload();

    public IBotCreds GetCreds()
        => _creds;

    // The owner writes the ids as Fluxer shows them, so the file holds them without the prefix.
    public void ModifyCredsFile(Action<IBotCreds> func)
    {
        inner.ModifyCredsFile(creds =>
        {
            var file = (Creds)creds;
            file.Fluxer ??= new();
            file.Fluxer.OwnerIds = (file.Fluxer.OwnerIds ?? []).Select(FluxerIdMap.WithPrefix).ToList();
            func(new FluxerCreds(file, links, sharesCache));
            file.Fluxer.OwnerIds = file.Fluxer.OwnerIds.Select(FluxerIdMap.WithoutPrefix).ToList();
        });

        // The bot finds the owner at the first start, and the owner commands work at once.
        inner.Reload();
    }
}
