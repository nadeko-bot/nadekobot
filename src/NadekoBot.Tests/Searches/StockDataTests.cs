#nullable enable
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Extensions.Time.Testing;
using Nadeko.Common;
using NadekoBot.Modules.Searches;
using NadekoBot.Modules.Searches.Charts;
using NadekoBot.Modules.Searches.Common;
using NadekoBot.Modules.Searches.Services;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Searches;

// The answers in testdata/stocks were recorded on 01.01.2027, a market holiday, so the last session is 31.12.2026.
// Only nasdaq-ant-intraday.json is older.
public class StockDataTests
{
    private static readonly string _dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "testdata", "stocks");

    // CoinGecko leaves out fields and sends null for some coins.
    private const string COINGECKO_COINS = """
        [
          {"id":"bitcoin","name":"Bitcoin","symbol":"btc","current_price":91234.5,"price_change_percentage_24h":-1.25,
           "market_cap":1810000000000,"circulating_supply":19950000,"total_supply":21000000,"market_cap_rank":1},
          {"id":"new-coin","name":"New Coin","symbol":"new","current_price":null,"market_cap":null,"market_cap_rank":null},
          {"id":"no-name","symbol":"nn","current_price":1}
        ]
        """;

    // ANT started to trade on 19.11.2026. The daily prices of its first two days.
    private const string ANT_DAILY = """
        {"chart":{"result":[{"meta":{"currency":"USD","instrumentType":"EQUITY","longName":"Anthropic, PBC","gmtoffset":-18000,
         "regularMarketTime":1795208400,"regularMarketPrice":88.91},"timestamp":[1795098600,1795185000],
         "indicators":{"quote":[{"open":[111.5,89.86],"high":[115.1,92.56],"low":[92.72,83.05],"close":[97.17,88.91],"volume":[857312300,400460300]}]}}]}}
        """;

    // A stock on a foreign exchange, without a price in dollars.
    private const string FOREIGN = """{"chart":{"result":[{"meta":{"currency":"CAD","instrumentType":"EQUITY","regularMarketPrice":30.5}}]}}""";

    // CoinMarketCap lists the coins from 00:00 UTC on 18.11.2026, and LATE_COIN from 23:30 UTC on 19.11.2026.
    private const int LATE_COIN = 98;
    private static readonly long _coinListed = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private static readonly long _lateCoinListed = new DateTimeOffset(2026, 11, 19, 23, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private sealed class FakeSiteHandler : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        public bool FailYahoo;
        public bool FailSessions;
        public string? NasdaqReferer;
        public readonly ConcurrentQueue<string> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Requests.Enqueue(uri.PathAndQuery);
            if (Fail || (FailYahoo && uri.Host == "query1.finance.yahoo.com"))
                return Answer("", HttpStatusCode.TooManyRequests);

            if (uri.Host == "charting.nasdaq.com")
                NasdaqReferer = request.Headers.Referrer?.ToString();

            return uri.AbsolutePath switch
            {
                "/api/v3/coins/markets" => Answer(COINGECKO_COINS),
                "/data-api/v3/cryptocurrency/historical" => Answer(CoinHistory(uri.Query)),
                "/v8/finance/chart/NVDA" => Recorded("yahoo-nvda.json"),
                "/v8/finance/chart/BRK-B" => Recorded("yahoo-brkb.json"),
                "/v8/finance/chart/ANT" => Answer(ANT_DAILY),
                "/v8/finance/chart/SHOP" => Answer(FOREIGN),
                "/v1/finance/search" => Recorded("yahoo-search-berkshire.json"),
                "/data/charting/historical" when uri.Query.Contains("symbol=NVDA&", StringComparison.Ordinal) => Recorded("nasdaq-nvda-historical.json"),
                "/data/charting/intraday" when FailSessions => Answer("", HttpStatusCode.Forbidden),
                "/data/charting/intraday" when uri.Query.Contains("symbol=ANT&", StringComparison.Ordinal) => Recorded("nasdaq-ant-intraday.json"),
                "/data/charting/historical" or "/data/charting/intraday" => Answer("{}"),
                _ => Answer(File.ReadAllText(Path.Combine(_dir, "yahoo-unknown.json")), HttpStatusCode.NotFound)
            };
        }

        private static Task<HttpResponseMessage> Recorded(string file)
            => Answer(File.ReadAllText(Path.Combine(_dir, file)));

        private static Task<HttpResponseMessage> Answer(string text, HttpStatusCode code = HttpStatusCode.OK)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(text) });
    }

    [Test]
    public async Task QuotesSearchAndCoins_ReadTheSiteAnswers_UseTheSecondSite_AndCacheTheResult()
    {
        using var handler = new FakeSiteHandler();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, false));
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 1, 18, 10, 0, TimeSpan.Zero));
        var svc = new StockDataService(factory, new MemoryBotCache(), new CandleChart(), time);

        var nvda = (await svc.GetQuoteAsync(" nvda ")).AsT0;
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(nvda.Symbol, Is.EqualTo("NVDA"));
        Assert.That(nvda.Name, Is.EqualTo("NVIDIA Corporation"));
        Assert.That(nvda.Exchange, Is.EqualTo("NasdaqGS"));
        Assert.That(nvda.Price, Is.EqualTo(134.85));

        // Nasdaq showed -1.82 and -1.33% for the same session.
        Assert.That(nvda.Change, Is.EqualTo(-1.82).Within(1e-9));
        Assert.That(nvda.ChangePercent, Is.EqualTo(-1.33).Within(0.005));
        Assert.That(nvda.Volume, Is.EqualTo(139_787_428));
        Assert.That(nvda.DayRange, Is.EqualTo(new PriceRange(133.91, 136.64)));
        Assert.That(nvda.YearRange, Is.EqualTo(new PriceRange(118.25, 243.37)));
        Assert.That(nvda.Time, Is.EqualTo(new DateTimeOffset(2026, 12, 31, 21, 0, 0, TimeSpan.Zero)));
        Assert.That(nvda.Candles, Has.Length.EqualTo(64));
        Assert.That(nvda.Candles[0].Time, Is.EqualTo(WallClock(2026, 10, 1, 0, 0)));
        Assert.That(nvda.Candles[^1], Is.EqualTo(new Candle(WallClock(2026, 12, 31, 0, 0), 135.45, 136.64, 133.91, 134.85, 140_789_800)));
        Assert.That(svc.GetChart(nvda)?.AsSpan(1, 3).ToArray(), Is.EqualTo("PNG"u8.ToArray()));

        Assert.That((await svc.GetQuoteAsync("NVDA")).AsT0, Is.SameAs(nvda));
        Assert.That(handler.Calls, Is.EqualTo(1));

        // Yahoo takes the class of a share after a dash, and both forms are one symbol.
        var brk = (await svc.GetQuoteAsync("brk.b")).AsT0;
        Assert.That(brk.Symbol, Is.EqualTo("BRK.B"));
        Assert.That(brk.Price, Is.EqualTo(587.01));
        Assert.That(brk.Change, Is.EqualTo(587.01 - 591.36).Within(1e-9));
        Assert.That((await svc.GetQuoteAsync("BRK-B")).AsT0, Is.SameAs(brk));
        Assert.That(handler.Calls, Is.EqualTo(2));

        // An unknown symbol does not go to the second site, and it does not pause the lookups of the others.
        Assert.That((await svc.GetQuoteAsync("ZZZQ")).AsT1, Is.EqualTo(StockError.NotFound));
        Assert.That((await svc.GetQuoteAsync("zzzq")).AsT1, Is.EqualTo(StockError.NotFound));
        Assert.That(handler.Calls, Is.EqualTo(3));
        Assert.That((await svc.GetQuoteAsync("SHOP")).AsT1, Is.EqualTo(StockError.NotFound), "the embed shows all prices in dollars");
        Assert.That(handler.Calls, Is.EqualTo(4));
        Assert.That((await svc.GetQuoteAsync("<script>")).AsT1, Is.EqualTo(StockError.NotFound));
        Assert.That(handler.Calls, Is.EqualTo(4), "text which is not a symbol sends no request");

        var match = (await svc.SearchAsync(" Berkshire ")).AsT0;
        Assert.That(match, Is.EqualTo(new StockMatch("BRK.B", "Berkshire Hathaway Inc.")));
        Assert.That(handler.Requests, Has.Some.EqualTo("/v1/finance/search?q=Berkshire&quotesCount=10&newsCount=0"));
        Assert.That((await svc.SearchAsync("berkshire")).AsT0, Is.EqualTo(match));
        Assert.That(handler.Calls, Is.EqualTo(5));

        // Yahoo refuses the bot: the quote comes from Nasdaq, with the same numbers and without the exchange.
        handler.FailYahoo = true;
        svc = new StockDataService(factory, new MemoryBotCache(), new CandleChart(), time);
        var second = (await svc.GetQuoteAsync("NVDA")).AsT0;
        Assert.That(handler.NasdaqReferer, Is.EqualTo("https://charting.nasdaq.com/dynamic/chart.html"));
        Assert.That(second.Exchange, Is.Null);
        Assert.That(second.Price, Is.EqualTo(134.85));
        Assert.That(second.Change, Is.EqualTo(-1.82).Within(1e-4));
        Assert.That(second.ChangePercent, Is.EqualTo(-1.33).Within(0.005));
        Assert.That(second.DayRange, Is.EqualTo(nvda.DayRange));
        Assert.That(second.YearRange, Is.EqualTo(nvda.YearRange));
        Assert.That(second.Time, Is.EqualTo(nvda.Time));
        Assert.That(second.Candles, Has.Length.EqualTo(64));
        Assert.That(second.Candles[^1], Is.EqualTo(nvda.Candles[^1] with { Volume = 141_320_400 }));
        Assert.That((await svc.GetQuoteAsync("BRK.B")).AsT1, Is.EqualTo(StockError.Unavailable), "Nasdaq has no class shares");

        // The failure pauses Yahoo for 30 s.
        handler.FailYahoo = false;
        var calls = handler.Calls;
        Assert.That((await svc.GetQuoteAsync("BRK.B")).AsT1, Is.EqualTo(StockError.Unavailable));
        Assert.That(handler.Calls, Is.EqualTo(calls));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.That((await svc.GetQuoteAsync("BRK.B")).IsT0);

        // .coins shows a coin with missing values, and skips a coin without a name.
        var crypto = new CryptoService(new MemoryBotCache(), factory, Substitute.For<IBotCreds>(), new CandleChart(), time);
        handler.Fail = true;
        Assert.That(await crypto.GetTopCoins(0), Is.Null);
        handler.Fail = false;
        calls = handler.Calls;
        Assert.That(await crypto.GetTopCoins(0), Is.Null, "after an error the bot waits 5 minutes");
        Assert.That(handler.Calls, Is.EqualTo(calls));
        time.Advance(TimeSpan.FromMinutes(5));
        var coins = (await crypto.GetTopCoins(0))!.ToArray();
        Assert.That(coins.Select(x => x.Name), Is.EqualTo(new[] { "Bitcoin", "New Coin" }));
        Assert.That(coins[0].CurrentPrice, Is.EqualTo(91234.5m));
        Assert.That(coins[0].MarketCapRank, Is.EqualTo(1));
        Assert.That(coins[1].CurrentPrice, Is.Null);
        Assert.That(coins[1].MarketCapRank, Is.Null);
        calls = handler.Calls;
        Assert.That(await crypto.GetTopCoins(0), Has.Count.EqualTo(2));
        Assert.That(handler.Calls, Is.EqualTo(calls));
    }

    // ANT started to trade at 11:48 on 19.11.2026. nasdaq-ant-intraday.json was recorded on 21.11.2026.
    [Test]
    public async Task YoungStocksAndCoins_GetTheLargestShorterFrameWith40Candles()
    {
        using var handler = new FakeSiteHandler();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, false));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 15, 0, 0, TimeSpan.Zero));

        // 2 daily candles. The 644 minutes of both sessions give 22 candles of 30m and 43 of 15m.
        // The 15:45 candle has the 16:00 minute, and it closes at the close of the day (97.17 and 88.91).
        var svc = new StockDataService(factory, new MemoryBotCache(), new CandleChart(), time);
        var ant = (await svc.GetQuoteAsync("ANT")).AsT0;
        Assert.That(handler.NasdaqReferer, Is.EqualTo("https://charting.nasdaq.com/dynamic/chart.html"));
        Assert.That(ant.Frame, Is.EqualTo(ChartFrame.M15));
        Assert.That(ant.Candles, Has.Length.EqualTo(43));
        Assert.That(ant.Candles[0], Is.EqualTo(new Candle(WallClock(2026, 11, 19, 11, 45), 110, 113.760002, 105.190002, 105.190002, 277_265_664)));
        Assert.That(ant.Candles[16], Is.EqualTo(new Candle(WallClock(2026, 11, 19, 15, 45), 95.695, 97.775002, 95.695, 97.17, 46_319_616)));
        Assert.That(ant.Candles[^1], Is.EqualTo(new Candle(WallClock(2026, 11, 20, 15, 45), 86.410004, 89.300003, 86.410004, 88.91, 22_701_440)));
        Assert.That(svc.GetChart(ant)?.AsSpan(1, 3).ToArray(), Is.EqualTo("PNG"u8.ToArray()));

        // Without the minute prices, the chart stays daily.
        handler.FailSessions = true;
        svc = new StockDataService(factory, new MemoryBotCache(), new CandleChart(), time);
        ant = (await svc.GetQuoteAsync("ANT")).AsT0;
        Assert.That(ant.Frame, Is.EqualTo(ChartFrame.Day));
        Assert.That(ant.Candles, Has.Length.EqualTo(2));

        // A coin of 87 hours has 4 daily candles, so the bot asks for 1h candles from its first day.
        var crypto = new CryptoService(new MemoryBotCache(), factory, Substitute.For<IBotCreds>(), new CandleChart(), time);
        var coin = new CmcResponseData { Id = 99, Name = "New Coin", Symbol = "NEW", Slug = "new-coin" };
        var chart = await crypto.GetChartAsync(coin, new CmcQuote { Price = 10.5, PercentChange24h = 5 });
        Assert.That(chart?.AsSpan(1, 3).ToArray(), Is.EqualTo("PNG"u8.ToArray()));
        Assert.That(handler.Requests,
            Has.Some.Contains($"timeStart={_coinListed}&timeEnd={time.GetUtcNow().ToUnixTimeSeconds()}&interval=1h"));

        // A coin which started at 23:30: 61 hours after 00:00 of its first day, 1h gives 38 candles, so the bot asks for 15m.
        var early = new FakeTimeProvider(new DateTimeOffset(2026, 11, 21, 13, 0, 0, TimeSpan.Zero));
        crypto = new CryptoService(new MemoryBotCache(), factory, Substitute.For<IBotCreds>(), new CandleChart(), early);
        coin = new CmcResponseData { Id = LATE_COIN, Name = "Late Coin", Symbol = "LATE", Slug = "late-coin" };
        Assert.That(await crypto.GetChartAsync(coin, new CmcQuote { Price = 10.5, PercentChange24h = 5 }), Is.Not.Null);
        var firstDay = new DateTimeOffset(2026, 11, 19, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var range = $"id={LATE_COIN}&convertId=2781&timeStart={firstDay}&timeEnd={early.GetUtcNow().ToUnixTimeSeconds()}";
        Assert.That(handler.Requests, Has.Some.Contains(range + "&interval=1h").And.Some.Contains(range + "&interval=15m"));
    }

    private static long WallClock(int year, int month, int day, int hour, int minute)
        => new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    // The full candles of the asked range, from the candle in which the coin was listed.
    private static string CoinHistory(string query)
    {
        var args = HttpUtility.ParseQueryString(query);
        var listed = args["id"] == LATE_COIN.ToString(CultureInfo.InvariantCulture) ? _lateCoinListed : _coinListed;
        var end = long.Parse(args["timeEnd"]!, CultureInfo.InvariantCulture);
        var step = args["interval"] switch
        {
            "1d" => 86_400,
            "4h" => 14_400,
            "1h" => 3_600,
            _ => 900
        };

        var start = Math.Max(long.Parse(args["timeStart"]!, CultureInfo.InvariantCulture), listed);
        var quotes = new StringBuilder();
        for (var t = start - (start % step); t + step <= end; t += step)
        {
            if (quotes.Length > 0)
                quotes.Append(',');

            quotes.Append(CultureInfo.InvariantCulture,
                $$$"""{"timeOpen":"{{{DateTimeOffset.FromUnixTimeSeconds(t):yyyy-MM-dd'T'HH:mm:ss'Z'}}}","quote":{"open":10,"high":11,"low":9,"close":10.5,"volume":1000}}""");
        }

        return $$$"""{"data":{"quotes":[{{{quotes}}}]}}""";
    }
}
