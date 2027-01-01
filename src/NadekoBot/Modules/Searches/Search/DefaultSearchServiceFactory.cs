using NadekoBot.Modules.Searches.Bing;
using NadekoBot.Modules.Searches.Brave;
using NadekoBot.Modules.Searches.DeepSeek;
using NadekoBot.Modules.Searches.DuckDuckGo;
using NadekoBot.Modules.Searches.Exa;
using NadekoBot.Modules.Searches.GoogleScrape;
using NadekoBot.Modules.Searches.Youtube;

namespace NadekoBot.Modules.Searches;

public sealed class DefaultSearchServiceFactory : ISearchServiceFactory, INService
{
    private readonly SearchesConfigService _scs;
    private readonly SearxSearchService _sss;
    private readonly YtDlpSearchService _ytdlp;
    private readonly BingScrapeService _bing;
    private readonly YoutubeDataApiSearchService _ytdata;
    private readonly InvidiousYtSearchService _iYtSs;
    private readonly ServiceYtSearchService _serviceYt;
    private readonly GoogleScrapeService _gscs;
    private readonly BraveSearchService _brave;
    private readonly DuckDuckGoScrapeService _ddg;
    private readonly DeepSeekSearchService _deepSeek;
    private readonly ExaSearchService _exa;
    private readonly BotPolicy _policy;

    public DefaultSearchServiceFactory(
        SearchesConfigService scs,
        BingScrapeService bing,
        GoogleScrapeService gscs,
        SearxSearchService sss,
        YtDlpSearchService ytdlp,
        YoutubeDataApiSearchService ytdata,
        InvidiousYtSearchService iYtSs,
        ServiceYtSearchService serviceYt,
        BraveSearchService brave,
        DuckDuckGoScrapeService ddg,
        DeepSeekSearchService deepSeek,
        ExaSearchService exa,
        BotPolicy policy)
    {
        _scs = scs;
        _sss = sss;
        _ytdlp = ytdlp;
        _bing = bing;
        _gscs = gscs;
        _iYtSs = iYtSs;
        _serviceYt = serviceYt;
        _ytdata = ytdata;
        _brave = brave;
        _ddg = ddg;
        _deepSeek = deepSeek;
        _exa = exa;
        _policy = policy;
    }

    public ISearchService GetSearchService(string? hint = null)
        => SearchEngineChoice.Web(_scs.Data, _policy) switch
        {
            WebSearchEngine.Google or WebSearchEngine.Bing => _bing,
            WebSearchEngine.Google_Scrape => _gscs,
            WebSearchEngine.Searx => _sss,
            WebSearchEngine.Brave => _brave,
            WebSearchEngine.DuckDuckGo => _ddg,
            WebSearchEngine.DeepSeek => _deepSeek,
            WebSearchEngine.Exa => _exa,
            _ => _bing
        };

    public ISearchService GetImageSearchService(string? hint = null)
        => SearchEngineChoice.Img(_scs.Data, _policy) switch
        {
            ImgSearchEngine.Google or ImgSearchEngine.Bing => _bing,
            ImgSearchEngine.Searx => _sss,
            ImgSearchEngine.Brave => _brave,
            ImgSearchEngine.DuckDuckGo => _ddg,
            _ => _bing
        };

    public IYoutubeSearchService GetYoutubeSearchService(string? hint = null)
        => SearchEngineChoice.Yt(_scs.Data, _policy) switch
        {
            YoutubeSearcher.YtDataApiv3 => _ytdata,
            YoutubeSearcher.Invidious => _iYtSs,
            YoutubeSearcher.Ytdlp => _ytdlp,
            YoutubeSearcher.Service => _serviceYt,
            _ => throw new ArgumentOutOfRangeException()
        };
}