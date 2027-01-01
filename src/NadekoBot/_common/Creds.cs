#nullable disable
using NadekoBot.Common.Yml;

namespace NadekoBot.Common;

public sealed class Creds : IBotCreds
{
    [Comment("DO NOT CHANGE THE VERSION MANUALLY")]
    public int Version { get; set; } = 21;

    [Comment("""Bot token. Do not share with anyone ever -> https://discordapp.com/developers/applications/""")]
    public string Token { get; set; }

    [Comment("""
             List of Ids of the users who have bot owner permissions
             **DO NOT ADD PEOPLE YOU DON'T TRUST**
             """)]
    public ICollection<ulong> OwnerIds { get; set; }

    [Comment(
        "Set to 'false' to ask Discord for no privileged intents. When 'true', the bot asks only for the privileged intents which your application has")]
    public bool UsePrivilegedIntents { get; set; }

    [Comment("""
             The number of shards that the bot will be running on.
             Leave at 1 if you don't know what you're doing.

             note: If you are planning to have more than one shard, then you must change botCache to 'redis'.
                   Also, in that case you should be using NadekoBot.Coordinator to start the bot, and it will correctly override this value.
             """)]
    public int TotalShards { get; set; }

    [Comment("""
             Runs the bot on Fluxer (https://fluxer.com) too, with the same database.
             Leave the token empty to use only Discord. Fill in only this token, and not the one above, to use only Fluxer.
             """)]
    public FluxerSettings Fluxer { get; set; }

    [Comment(
        """
        Login to https://console.cloud.google.com, create a new project, go to APIs & Services -> Library -> YouTube Data API and enable it.
        Then, go to APIs and Services -> Credentials and click Create credentials -> API key.
        Used only for Youtube Data Api (at the moment).
        """)]
    public string GoogleApiKey { get; set; }

    [Comment("""
             Server count reports to discordbotlist.com and discords.com. Meant for use on global Nadeko.
             Vote rewards come from NadekoBot.VotesApi through NadekoBot.Coordinator.
             """)]
    public VotesSettings Votes { get; set; }

    [Comment("""
             Patreon auto reward system settings.
             go to https://www.patreon.com/portal -> my clients -> create client
             """)]
    public PatreonSettings Patreon { get; set; }

    [Comment("""Api key for sending stats to DiscordBotList.""")]
    public string BotListToken { get; set; }

    [Comment("""API key for AI services (agent). OpenAI-compatible.""")]
    public string AiApiKey { get; set; }

    // kept for migration from gpt3ApiKey -> aiApiKey
    public string Gpt3ApiKey { get; set; }

    [Comment("""
             Which cache implementation should bot use.
             'memory' - Cache will be in memory of the bot's process itself. Only use this on bots with a single shard. When the bot is restarted the cache is reset. 
             'redis' - Uses redis (which needs to be separately downloaded and installed). The cache will persist through bot restarts. You can configure connection string in creds.yml
             """)]
    public BotCacheImplemenation BotCache { get; set; }

    [Comment("""
             Redis connection string. Don't change if you don't know what you're doing.
             Only used if botCache is set to 'redis'
             """)]
    public string RedisOptions { get; set; }

    [Comment("""Database options. Don't change if you don't know what you're doing. Leave null for default values""")]
    public DbOptions Db { get; set; }

    [Comment("""
             Address and port of the coordinator endpoint. Leave empty for default.
             Change only if you've changed the coordinator address or port.
             """)]
    public string CoordinatorUrl { get; set; }

    [Comment(
        """Api key obtained on https://rapidapi.com (go to MyApps -> Add New App -> Enter Name -> Application key)""")]
    public string RapidApiKey { get; set; }

    [Comment("""
             https://locationiq.com api key (register and you will receive the token in the email).
             Used only for .time command.
             """)]
    public string LocationIqApiKey { get; set; }

    [Comment("""
             https://timezonedb.com api key (register and you will receive the token in the email).
             Used only for .time command
             """)]
    public string TimezoneDbApiKey { get; set; }

    [Comment("""
             https://pro.coinmarketcap.com/account/ api key. There is a free plan for personal use.
             Used for cryptocurrency related commands.
             """)]
    public string CoinmarketcapApiKey { get; set; }

//     [Comment(@"https://polygon.io/dashboard/api-keys api key. Free plan allows for 5 queries per minute.
// Used for stocks related commands.")]
//     public string PolygonIoApiKey { get; set; }

    [Comment("""Api key used for Osu related commands. Obtain this key at https://osu.ppy.sh/p/api""")]
    public string OsuApiKey { get; set; }

    [Comment("""
             Optional Trovo client id.
             You should use this if Trovo stream notifications stopped working or you're getting ratelimit errors.
             """)]
    public string TrovoClientId { get; set; }

    [Comment("""Obtain by creating an application at https://dev.twitch.tv/console/apps""")]
    public string TwitchClientId { get; set; }

    [Comment("""Obtain by creating an application at https://dev.twitch.tv/console/apps""")]
    public string TwitchClientSecret { get; set; }

    [Comment("""
             Command and args which will be used to restart the bot.
             Only used if bot is executed directly (NOT through the coordinator)
             placeholders: 
                 {0} -> shard id 
                 {1} -> total shards
             Linux default
                 cmd: NadekoBot
                 args: "{0}"
             Windows default
                 cmd: NadekoBot.exe
                 args: "{0}"
             """)]
    public RestartConfig RestartCommand { get; set; }


    [Comment("""
             Url and api key to a seq server. If url is set, bot will try to send logs to it.
             """)]
    public SeqConfig Seq { get; set; }

    [Comment("""Official Steam api key.""")]
    public string SteamApiKey { get; set; }

    [Comment("""
             Brave Search API key. Register at https://api-dashboard.search.brave.com and create an API key.
             Used for .search and .image commands when search engine is set to 'Brave' in searches.yml
             """)]
    public string BraveSearchApiKey { get; set; }

    [Comment("""
             DeepSeek API key. Create one at https://platform.deepseek.com/api_keys
             Used for the .search command and the web search of the AI agent when webSearchEngine is set to 'DeepSeek' in searches.yml
             """)]
    public string DeepSeekApiKey { get; set; }

    [Comment("""
             Exa API key. Create one at https://dashboard.exa.ai/api-keys
             Used for the .search command and the web search of the AI agent when webSearchEngine is set to 'Exa' in searches.yml
             """)]
    public string ExaApiKey { get; set; }

    [Comment("""
             OMDb API key. Used only for the .movie command.
             Get a free key (1,000 requests per day) at https://www.omdbapi.com/apikey.aspx
             The NADEKOBOT_OMDB_API_KEY environment variable overrides this value.
             """)]
    public string OmdbApiKey { get; set; }

    public Creds()
    {
        Token = string.Empty;
        UsePrivilegedIntents = true;
        OwnerIds = new List<ulong>();
        TotalShards = 1;
        Fluxer = new();
        GoogleApiKey = string.Empty;
        Votes = new VotesSettings();
        Patreon = new PatreonSettings(string.Empty, string.Empty, string.Empty, string.Empty);
        BotListToken = string.Empty;
        AiApiKey = string.Empty;
        Gpt3ApiKey = string.Empty;
        BotCache = BotCacheImplemenation.Memory;
        RedisOptions = "localhost:6379,syncTimeout=30000,responseTimeout=30000,allowAdmin=true,password=";
        Db = new DbOptions()
        {
            Type = "sqlite",
            ConnectionString = "Data Source=data/NadekoBot.db"
        };

        CoordinatorUrl = "http://localhost:3442";

        RestartCommand = new RestartConfig();

        Seq = new();
        SteamApiKey = string.Empty;
        BraveSearchApiKey = string.Empty;
        DeepSeekApiKey = string.Empty;
        ExaApiKey = string.Empty;
        OmdbApiKey = string.Empty;
    }

    public sealed class FluxerSettings
    {
        public const string DEFAULT_URL = "https://fluxer.com";

        [Comment("""Token of the Fluxer bot. Do not share with anyone ever""")]
        public string Token { get; set; } = string.Empty;

        [Comment("""
                 List of Ids of the Fluxer users who have bot owner permissions on Fluxer.
                 The owners above have no owner permissions on Fluxer.
                 """)]
        public ICollection<ulong> OwnerIds { get; set; } = new List<ulong>();

        [Comment("""
                 Address of the Fluxer server. Change it only if you use another Fluxer server.
                 It must use https, except for a server on this machine.
                 """)]
        public string Url { get; set; } = DEFAULT_URL;
    }

    public class DbOptions
        : IDbOptions
    {
        [Comment("""
                 Database type. Only "sqlite" is supported.
                 Default is "sqlite"
                 """)]
        public string Type { get; set; }

        [Comment("""
                 Database connection string.
                 Default is "Data Source=data/NadekoBot.db"
                 """)]
        public string ConnectionString { get; set; }
    }

    public sealed record PatreonSettings : IPatreonSettings
    {
        public string ClientId { get; set; }
        public string AccessToken { get; set; }
        public string RefreshToken { get; set; }
        public string ClientSecret { get; set; }

        [Comment(
            """Campaign ID of your patreon page. Go to your patreon page (make sure you're logged in) and type "prompt('Campaign ID', window.patreon.bootstrap.creator.data.id);" in the console. (ctrl + shift + i)""")]
        public string CampaignId { get; set; }

        public PatreonSettings(
            string accessToken,
            string refreshToken,
            string clientSecret,
            string campaignId)
        {
            AccessToken = accessToken;
            RefreshToken = refreshToken;
            ClientSecret = clientSecret;
            CampaignId = campaignId;
        }

        public PatreonSettings()
        {
        }
    }

    public sealed record VotesSettings : IVotesSettings
    {
        public string DblApiKey { get; set; }
        public string DiscordsApiKey { get; set; }
    }
}

public sealed class SeqConfig
{
    public string Url { get; init; }
    public string ApiKey { get; init; }
}