namespace NadekoBot.Common.Fluxer;

/// <summary>The settings of creds.yml as the Fluxer side sees them: its own token and owners, one shard, and all the rest shared.</summary>
public sealed class FluxerCreds(Creds creds, AccountLinks links) : IBotCreds
{
    public string Token
        => creds.Fluxer.Token;

    // The bot sees a linked owner with the Discord id, and the file keeps the Fluxer id.
    public ICollection<ulong> OwnerIds
    {
        get => creds.Fluxer.OwnerIds.Select(links.ToBot).ToArray();
        set => creds.Fluxer.OwnerIds = value.Select(links.ToFluxer).ToList();
    }

    public int TotalShards
        => 1;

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

    public BotCacheImplemenation BotCache
    {
        get => creds.BotCache;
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

public sealed class FluxerCredsProvider(BotCredsProvider inner, AccountLinks links) : IBotCredsProvider
{
    private readonly FluxerCreds _creds = new(inner.AllCreds, links);

    public void Reload()
        => inner.Reload();

    public IBotCreds GetCreds()
        => _creds;

    // The owner writes the ids as Fluxer shows them, so the file holds them without the prefix.
    public void ModifyCredsFile(Action<IBotCreds> func)
        => inner.ModifyFile(file =>
        {
            file.Fluxer.OwnerIds = file.Fluxer.OwnerIds.Select(FluxerIdMap.WithPrefix).ToList();
            func(new FluxerCreds(file, links));
            file.Fluxer.OwnerIds = file.Fluxer.OwnerIds.Select(FluxerIdMap.WithoutPrefix).ToList();
        });
}
