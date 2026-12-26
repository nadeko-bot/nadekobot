using NadekoBot.Common.Yml;

namespace NadekoBot.Modules.Searches;

public sealed class SearchesConfig
{
    [Comment("DO NOT CHANGE THE VERSION MANUALLY")]
    public int Version { get; set; } = 10;

    [Comment("""
             Which engine should .search command
             'bing' - default. Scrapes the Bing webpage for results. May break. Requires no api keys.
             'google_scrape' - scrapes the Google webpage for results. May break. Requires no api keys.
             'searx' - requires at least one searx instance specified in the 'searxInstances' property below
             'brave' - Brave Search API. Requires braveSearchApiKey set in creds.yml
             'duckduckgo' - scrapes DuckDuckGo HTML results. Requires no api keys. May break.
             'deepseek' - DeepSeek Search API. Paid. Requires deepSeekApiKey set in creds.yml. Has no safe search, so results can be adult.
             'exa' - Exa Search API. Paid, with free monthly credits. Requires exaApiKey set in creds.yml
             """)]
    public WebSearchEngine WebSearchEngine { get; set; } = WebSearchEngine.Bing;

    [Comment("""
             Which engine should .image command use
             'bing' - default. Scrapes the Bing webpage for image results. May break. Requires no api keys.
             'searx' requires at least one searx instance specified in the 'searxInstances' property below
             'brave' - Brave Search API. Requires braveSearchApiKey set in creds.yml
             'duckduckgo' - scrapes DuckDuckGo image results. Requires no api keys. May break.
             """)]
    public ImgSearchEngine ImgSearchEngine { get; set; } = ImgSearchEngine.Bing;


    [Comment("""
             Which search provider will be used for the `.youtube` and `.q` commands.

             - `ytDataApiv3` - uses google's official youtube data api. Requires `GoogleApiKey` set in creds and youtube data api enabled in developers console. `.q` is not supported for this setting. It will fallback to yt-dlp.

             - `ytdlp` - default, recommended easy, uses `yt-dlp`. Requires `yt-dlp` to be installed and it's path added to env variables

             - `invidious` - recommended advanced, uses invidious api. Requires at least one invidious instance specified in the `invidiousInstances` property

             - `service` - uses a NadekoBot music service for search and music. Requires `musicServiceUrl` below and the key in the NADEKOBOT_MUSIC_SERVICE_KEY environment variable
             """)]
    public YoutubeSearcher YtProvider { get; set; } = YoutubeSearcher.Ytdlp;

    [Comment("""
             Url of the NadekoBot music service which 'service' as the 'ytProvider' uses. Example: `http://10.0.0.5:8080`
             The key goes in the NADEKOBOT_MUSIC_SERVICE_KEY environment variable.
             """)]
    public string MusicServiceUrl { get; set; } = string.Empty;

    [Comment("""
             Set the searx instance urls in case you want to use 'searx' for either img or web search.
             Nadeko will use a random one for each request.
             Use a fully qualified url. Example: `https://my-searx-instance.mydomain.com`
             Instances specified must support 'format=json' query parameter.
             - In case you're running your own searx instance, set

             search:
               formats:
                 - json

             in 'searxng/settings.yml' on your server

             - If you're using a public instance, make sure that the instance you're using supports it (they usually don't)
             """)]
    public List<string> SearxInstances { get; set; } = new List<string>();

    [Comment("""
             Set the invidious instance urls in case you want to use 'invidious' for `.youtube` search
             Nadeko will use a random one for each request.
             Use a fully qualified url. Example: https://my-invidious-instance.mydomain.com

             Instances specified must have api available.
             You check that by opening an api endpoint in your browser. For example: https://my-invidious-instance.mydomain.com/api/v1/trending
             """)]
    public List<string> InvidiousInstances { get; set; } = new List<string>();

    [Comment("""
             Whether a self-hosted bot checks YouTube live streams for .streamadd with yt-dlp.
             The bot uses the first source which is set: an instance in 'invidiousInstances', the music service, then yt-dlp.
             yt-dlp must be installed. A bot of a hosting service ignores this setting.
             """)]
    public bool YtdlpStreamChecks { get; set; } = true;

    [Comment("Maximum number of followed streams per server")]
    public FollowedStreamConfig FollowedStreams { get; set; } = new FollowedStreamConfig();

    [Comment("Maximum number of feeds per server")]
    public int MaxFeeds { get; set; } = 10;
}

public sealed class FollowedStreamConfig
{
    [Comment("Maximum number of streams that each server can follow. -1 for infinite")]
    public int MaxCount { get; set; } = 10;
}

public enum YoutubeSearcher
{
    YtDataApiv3 = 0,
    Ytdl = 1,
    Ytdlp = 1,
    Invid = 3,
    Invidious = 3,
    Service = 4
}