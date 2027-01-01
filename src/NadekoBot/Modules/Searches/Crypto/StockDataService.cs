using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NadekoBot.Modules.Searches.Charts;
using OneOf;

namespace NadekoBot.Modules.Searches;

public enum StockError
{
    NotFound,
    Unavailable
}

public sealed record StockQuote(
    string Symbol,
    string Name,
    string? Exchange,
    double Price,
    double Change,
    double ChangePercent,
    double? Volume,
    PriceRange? DayRange,
    PriceRange? YearRange,
    DateTimeOffset? Time,
    Candle[] Candles,
    ChartFrame Frame = ChartFrame.Day);

public sealed record StockMatch(string Symbol, string Name);

// Stock and ETF quotes and chart candles from Yahoo, or from the charting site of Nasdaq when Yahoo fails.
public sealed class StockDataService(
    IHttpClientFactory httpFactory,
    IBotCache cache,
    CandleChart charts,
    TimeProvider? timeProvider = null) : INService
{
    public const int MAX_SYMBOL_LENGTH = 10;
    public const int MAX_QUERY_LENGTH = 50;

    // US symbols have at most 5 characters before a class or series suffix (BRK.B), so a longer word is a name.
    private const int MAX_ROOT_LENGTH = 5;
    private const int CHART_MONTHS = 3;
    private const int MAX_LOOKUPS = 20;

    // A stock with fewer daily candles gets a chart of its last sessions with the largest frame which gives 40 candles.
    private const int MIN_DAILY_CANDLES = 20;
    private const int MIN_FRAME_CANDLES = 40;
    private const int CHART_CACHE_SIZE = 32;
    private const int SECONDS_PER_MINUTE = 60;
    private const int SECONDS_PER_DAY = 86_400;
    private const int MINUTES_PER_DAY = 24 * 60;
    private const int SESSION_OPEN = (9 * 60) + 30;
    private const int SESSION_CLOSE = 16 * 60;
    private const double MAX_PRICE = 1e12;
    private const string YAHOO = "Yahoo";
    private const string YAHOO_API = "https://query1.finance.yahoo.com/";
    private const string NASDAQ = "Nasdaq";
    private const string NASDAQ_API = "https://charting.nasdaq.com/data/charting/";
    private const string EQUITY = "EQUITY";
    private const string ETF = "ETF";
    private const string USD = "USD";
    private const string SEARCH_KEY_PREFIX = "stock:search:";

    private static readonly TimeSpan _quoteExpiry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _closedExpiry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan _missingExpiry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _gateWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _gatePause = TimeSpan.FromSeconds(30);

    // The quotes change only from 4:00 to 20:00 New York time on weekdays.
    private static readonly TimeSpan _dataStart = TimeSpan.FromHours(4);
    private static readonly TimeSpan _dataEnd = TimeSpan.FromHours(20);

    // A quote from the second site, without daily candles or without the sessions of a young stock, so the full one comes back soon after a failure.
    private static readonly TimeSpan _partialExpiry = TimeSpan.FromMinutes(1);

    // The charting site answers 403 without this referer.
    private static readonly Uri _nasdaqReferer = new("https://charting.nasdaq.com/dynamic/chart.html");

    private static readonly ChartFrame[] _stockFrames = [ChartFrame.M30, ChartFrame.M15, ChartFrame.M5, ChartFrame.M1];

    private static readonly TimeZoneInfo? _newYork =
        TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone) ? zone : null;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SingleFlight<string, OneOf<StockQuote, StockError>> _loads = new();
    private readonly SingleFlight<string, OneOf<StockMatch, StockError>> _searches = new();
    private readonly LookupGate _gate = new(MAX_LOOKUPS, _gateWindow, _gatePause, timeProvider ?? TimeProvider.System);

    // The search has its own gate, so a failed search does not stop the quotes.
    private readonly LookupGate _searchGate = new(MAX_LOOKUPS, _gateWindow, _gatePause, timeProvider ?? TimeProvider.System);

    // Nasdaq has two gates, so a failure of the sessions of a young stock does not stop the second source of the quotes.
    private readonly LookupGate _nasdaqGate = new(MAX_LOOKUPS, _gateWindow, _gatePause, timeProvider ?? TimeProvider.System);
    private readonly LookupGate _sessionsGate = new(MAX_LOOKUPS, _gateWindow, _gatePause, timeProvider ?? TimeProvider.System);

    private readonly ChartCache _charts = new(CHART_CACHE_SIZE, _closedExpiry, timeProvider ?? TimeProvider.System);

    private enum FetchStatus
    {
        Ok,
        Missing,
        Failed
    }

    private readonly record struct Fetched<T>(FetchStatus Status, T? Data);

    public static bool IsSymbol(ReadOnlySpan<char> text)
    {
        if (text.Length is 0 or > MAX_SYMBOL_LENGTH || !char.IsAsciiLetterOrDigit(text[0]))
            return false;

        var suffix = text.IndexOfAny('.', '-');
        if ((suffix < 0 ? text.Length : suffix) > MAX_ROOT_LENGTH)
            return false;

        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))
                return false;
        }

        return true;
    }

    public async Task<OneOf<StockQuote, StockError>> GetQuoteAsync(string text)
    {
        var trimmed = text.Trim();
        if (!IsSymbol(trimmed))
            return StockError.NotFound;

        var symbol = Normalize(trimmed);
        if ((await cache.GetAsync(QuoteKey(symbol))).TryPickT0(out var cached, out _))
            return cached;

        if ((await cache.GetAsync(MissingKey(symbol))).IsT0)
            return StockError.NotFound;

        return await _loads.RunAsync(symbol, this, static (self, s) => self.LoadQuoteInternalAsync(s));
    }

    public async Task<OneOf<StockMatch, StockError>> SearchAsync(string text)
    {
        var query = text.Trim();
        if (query.Length is 0 or > MAX_QUERY_LENGTH)
            return StockError.NotFound;

        var key = SearchKey(query);
        if ((await cache.GetAsync(key)).TryPickT0(out var cached, out _))
            return cached.Symbol.Length > 0 ? cached : StockError.NotFound;

        return await _searches.RunAsync(key.Key,
            (self: this, query, key),
            static (state, _) => state.self.SearchInternalAsync(state.query, state.key));
    }

    private async Task<OneOf<StockMatch, StockError>> SearchInternalAsync(string query, TypedKey<StockMatch> key)
    {
        try
        {
            charts.WarmUp();
            var found = await GetInternalAsync(YAHOO,
                $"{YAHOO_API}v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount=10&newsCount=0",
                FinanceJsonContext.Default.YahooSearch,
                _searchGate);

            if (found.Status != FetchStatus.Ok)
                return StockError.Unavailable;

            var match = new StockMatch("", "");
            foreach (var item in found.Data?.Quotes ?? [])
            {
                // Yahoo writes the class of a US share after a dash. A dot starts the code of a foreign exchange (AAPL.TO).
                if (item?.Symbol is not { } symbol || symbol.Contains('.') || !IsSymbol(symbol) || !IsStockOrEtf(item.QuoteType))
                    continue;

                symbol = Normalize(symbol);
                match = new(symbol, item.LongName ?? item.ShortName ?? symbol);
                break;
            }

            await cache.AddAsync(key, match, _missingExpiry);
            return match.Symbol.Length > 0 ? match : StockError.NotFound;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to search the stocks for {Query}", query);
            return StockError.Unavailable;
        }
    }

    public byte[]? GetChart(StockQuote quote)
    {
        if (quote.Candles.Length == 0)
            return null;

        ref readonly var last = ref quote.Candles[^1];
        var image = _charts.Get(quote.Symbol, quote.Frame, last);
        if (image is not null)
            return image;

        try
        {
            // A shorter frame shows the change of the day in its title, as the embed does.
            double? previousClose = quote.Frame == ChartFrame.Day ? null : quote.Price - quote.Change;
            image = charts.Render(quote.Candles, new(quote.Symbol, quote.Name, quote.Exchange, quote.Frame, previousClose));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to draw the chart of {Symbol}", quote.Symbol);
            return null;
        }

        _charts.Set(quote.Symbol, quote.Frame, last, image);
        return image;
    }

    private async Task<OneOf<StockQuote, StockError>> LoadQuoteInternalAsync(string symbol)
    {
        try
        {
            charts.WarmUp();
            var result = await LoadYahooInternalAsync(symbol);
            var second = result.TryPickT1(out var error, out _) && error == StockError.Unavailable;
            if (second)
                result = await LoadNasdaqInternalAsync(symbol);

            if (result.TryPickT1(out error, out var quote))
            {
                // Nasdaq does not have all symbols, so only the answer of Yahoo is final.
                if (error == StockError.NotFound && !second)
                    await cache.AddAsync(MissingKey(symbol), true, _missingExpiry);

                return error;
            }

            var complete = !second && quote.Candles.Length > 0;
            if (quote.Candles.Length < MIN_DAILY_CANDLES)
            {
                var sessions = await GetSessionMinutesInternalAsync(symbol);
                complete &= sessions is not null;
                var (frame, candles) = PickFrameInternal(quote.Candles, KeepSessionMinutesInternal(sessions));
                quote = quote with { Frame = frame, Candles = candles };
            }

            GetChart(quote);
            await cache.AddAsync(QuoteKey(symbol), quote, complete ? QuoteExpiryInternal() : _partialExpiry);
            return quote;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unable to load the stock {Symbol}", symbol);
            return StockError.Unavailable;
        }
    }

    private async Task<OneOf<StockQuote, StockError>> LoadYahooInternalAsync(string symbol)
    {
        var found = await GetInternalAsync(YAHOO,
            $"{YAHOO_API}v8/finance/chart/{symbol.Replace('.', '-')}?range={CHART_MONTHS}mo&interval=1d",
            FinanceJsonContext.Default.YahooChartEnvelope,
            _gate);

        if (found.Status == FetchStatus.Missing)
            return StockError.NotFound;

        if (found.Data?.Chart?.Result is not [{ Meta: { } meta } data, ..])
            return StockError.Unavailable;

        // The bot shows all prices in dollars.
        if (!IsStockOrEtf(meta.InstrumentType) || !string.Equals(meta.Currency, USD, StringComparison.Ordinal))
            return StockError.NotFound;

        var price = Clean(meta.Price);
        if (!(price > 0))
            return StockError.Unavailable;

        var candles = BuildYahooCandlesInternal(data, meta.GmtOffset ?? 0);
        var previous = PreviousCloseInternal(candles, meta, price);
        return new StockQuote(symbol,
            meta.LongName ?? meta.ShortName ?? symbol,
            meta.Exchange,
            price,
            previous > 0 ? price - previous : 0,
            previous > 0 ? (price - previous) / previous * 100 : 0,
            meta.Volume > 0 ? meta.Volume : null,
            new PriceRange(Clean(meta.DayLow), Clean(meta.DayHigh)).OrNull(),
            new PriceRange(Clean(meta.YearLow), Clean(meta.YearHigh)).OrNull(),
            meta.Time is { } time ? DateTimeOffset.FromUnixTimeSeconds(time) : null,
            candles);
    }

    private static Candle[] BuildYahooCandlesInternal(YahooChartResult data, long gmtOffset)
    {
        if (data.Timestamps is not { } times || data.Indicators?.Quote is not [{ } rows, ..])
            return [];

        var candles = new List<Candle>(times.Length);
        for (var i = 0; i < times.Length; i++)
        {
            AddCandleInternal(candles,
                (times[i] ?? 0) + gmtOffset,
                At(rows.Open, i),
                At(rows.High, i),
                At(rows.Low, i),
                At(rows.Close, i),
                At(rows.Volume, i));
        }

        return candles.ToArray();

        static double At(double?[]? values, int i)
            => i < values?.Length ? values[i] ?? 0 : 0;
    }

    // The close of the day before the price. chartPreviousClose of Yahoo is the close before the whole range.
    private static double PreviousCloseInternal(Candle[] candles, YahooMeta meta, double price)
    {
        var day = meta.Time is { } time ? (time + (meta.GmtOffset ?? 0)) / SECONDS_PER_DAY
            : candles.Length > 0 ? candles[^1].Time / SECONDS_PER_DAY
            : 0;

        for (var i = candles.Length - 1; i >= 0; i--)
        {
            if (candles[i].Time / SECONDS_PER_DAY < day)
                return candles[i].Close;
        }

        // A stock has no earlier candle on its first day.
        return meta.ChangePercent is { } percent and > -100 ? price / (1 + (percent / 100)) : 0;
    }

    // Nasdaq gives no exchange, and it has no class shares (BRK.B).
    private async Task<OneOf<StockQuote, StockError>> LoadNasdaqInternalAsync(string symbol)
    {
        if (symbol.Contains('.'))
            return StockError.Unavailable;

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var found = await GetInternalAsync(NASDAQ,
            string.Create(CultureInfo.InvariantCulture,
                $"{NASDAQ_API}historical?symbol={symbol}&date={today.AddYears(-1):yyyy-MM-dd}~{today:yyyy-MM-dd}&includeLatestIntradayData=1"),
            FinanceJsonContext.Default.NasdaqDailyChart,
            _nasdaqGate,
            _nasdaqReferer);

        if (found.Data is not { } data)
            return StockError.Unavailable;

        if (data.Latest is not { } latest)
            return StockError.NotFound;

        var price = Clean(latest.Close);
        if (!(price > 0))
            return StockError.Unavailable;

        var year = new List<Candle>((data.Days?.Length ?? 0) + 1);
        foreach (ref readonly var day in data.Days.AsSpan())
            AddCandleInternal(year, day.Time, day.Open, day.High, day.Low, day.Close, day.Volume);

        // The daily data gets the session of today only after its end.
        AddCandleInternal(year, latest.Time, latest.Open, latest.High, latest.Low, latest.Close, latest.Volume);

        double low = double.MaxValue, high = 0;
        foreach (var candle in year)
        {
            low = Math.Min(low, candle.Low);
            high = Math.Max(high, candle.High);
        }

        var chartStart = new DateTimeOffset(today.AddMonths(-CHART_MONTHS), TimeOnly.MinValue, TimeSpan.Zero).ToUnixTimeSeconds();
        var first = year.FindIndex(x => x.Time >= chartStart);
        return new StockQuote(symbol,
            data.Company ?? symbol,
            null,
            price,
            Clean(latest.Change),
            Clean(latest.ChangePercent),
            latest.Volume > 0 ? latest.Volume : null,
            new PriceRange(Clean(latest.Low), Clean(latest.High)).OrNull(),
            new PriceRange(low, high).OrNull(),
            FromNewYorkInternal(latest.Time),
            first < 0 ? [] : year[first..].ToArray());
    }

    // Time is the New York wall clock written as UTC, in seconds. The rows come with the oldest day first.
    private static void AddCandleInternal(
        List<Candle> candles,
        long time,
        double open,
        double high,
        double low,
        double close,
        double volume)
    {
        open = Clean(open);
        high = Clean(high);
        low = Clean(low);
        close = Clean(close);
        var start = time - (time % SECONDS_PER_DAY);
        if (start <= 0
            || !(open > 0 && high > 0 && low > 0 && close > 0)
            || (candles.Count > 0 && start <= candles[^1].Time))
            return;

        candles.Add(new(start,
            open,
            Math.Max(high, Math.Max(open, close)),
            Math.Min(low, Math.Min(open, close)),
            close,
            volume > 0 ? volume : 0));
    }

    // The candles of Yahoo and the latest session of Nasdaq have 32-bit prices (134.85000610351562). Gives 0 for a bad value.
    private static double Clean(double? value)
        => value is { } number && Math.Abs(number) < MAX_PRICE ? Math.Round(number, Math.Abs(number) >= 1 ? 4 : 8) : 0;

    private TimeSpan QuoteExpiryInternal()
    {
        if (_newYork is null)
            return _quoteExpiry;

        var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _newYork);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || local.TimeOfDay >= _dataEnd)
            return _closedExpiry;

        if (local.TimeOfDay >= _dataStart)
            return _quoteExpiry;

        var untilStart = _dataStart - local.TimeOfDay;
        return untilStart < _quoteExpiry ? _quoteExpiry : untilStart > _closedExpiry ? _closedExpiry : untilStart;
    }

    // Null when the request fails.
    private async Task<NasdaqMinute[]?> GetSessionMinutesInternalAsync(string symbol)
    {
        var found = await GetInternalAsync(NASDAQ,
            $"{NASDAQ_API}intraday?symbol={symbol}&mostRecent=5&includeLatestIntradayData=1",
            FinanceJsonContext.Default.NasdaqMinuteChart,
            _sessionsGate,
            _nasdaqReferer);

        return found.Data is { } data ? data.MarketData ?? [] : null;
    }

    private static NasdaqMinute[] KeepSessionMinutesInternal(NasdaqMinute[]? sessions)
    {
        var minutes = new List<NasdaqMinute>(sessions?.Length ?? 0);
        foreach (ref readonly var minute in sessions.AsSpan())
        {
            if (minute.Value > 0 && IsSessionMinute(minute.Time) && (minutes.Count == 0 || minute.Time > minutes[^1].Time))
                minutes.Add(minute);
        }

        return minutes.ToArray();
    }

    // The largest frame with at least 40 candles, else the series with the most candles.
    private static (ChartFrame Frame, Candle[] Candles) PickFrameInternal(Candle[] daily, ReadOnlySpan<NasdaqMinute> minutes)
    {
        var best = ChartFrame.Day;
        var bestCount = daily.Length;
        foreach (var frame in _stockFrames)
        {
            var count = CountCandlesInternal(minutes, frame.Seconds());
            if (count <= bestCount)
                continue;

            best = frame;
            bestCount = count;
            if (count >= MIN_FRAME_CANDLES)
                break;
        }

        if (best == ChartFrame.Day)
            return (best, daily);

        var candles = BuildFrameCandlesInternal(minutes, best.Seconds(), bestCount);
        CloseSessionsInternal(candles, daily);
        return (best, candles);
    }

    // The minute prices do not have the closing auction, so the official close of a day comes from its daily candle.
    private static void CloseSessionsInternal(Span<Candle> candles, ReadOnlySpan<Candle> daily)
    {
        var d = 0;
        for (var i = 0; i < candles.Length; i++)
        {
            var day = candles[i].Time / SECONDS_PER_DAY;
            if (i + 1 < candles.Length && candles[i + 1].Time / SECONDS_PER_DAY == day)
                continue;

            while (d < daily.Length && daily[d].Time / SECONDS_PER_DAY < day)
                d++;

            if (d == daily.Length)
                return;

            if (daily[d].Time / SECONDS_PER_DAY != day)
                continue;

            ref var candle = ref candles[i];
            var close = daily[d].Close;
            candle = candle with { High = Math.Max(candle.High, close), Low = Math.Min(candle.Low, close), Close = close };
        }
    }

    private static int CountCandlesInternal(ReadOnlySpan<NasdaqMinute> minutes, int seconds)
    {
        var count = 0;
        var bucket = long.MinValue;
        foreach (ref readonly var minute in minutes)
        {
            var start = BucketOf(minute.Time, seconds);
            if (start == bucket)
                continue;

            count++;
            bucket = start;
        }

        return count;
    }

    private static Candle[] BuildFrameCandlesInternal(ReadOnlySpan<NasdaqMinute> minutes, int seconds, int count)
    {
        var candles = new Candle[count];
        var n = -1;
        var bucket = long.MinValue;
        foreach (ref readonly var minute in minutes)
        {
            var start = BucketOf(minute.Time, seconds);
            if (start != bucket)
            {
                candles[++n] = new(start, minute.Value, minute.Value, minute.Value, minute.Value, Math.Max(minute.Volume, 0));
                bucket = start;
                continue;
            }

            ref var candle = ref candles[n];
            candle = candle with
            {
                High = Math.Max(candle.High, minute.Value),
                Low = Math.Min(candle.Low, minute.Value),
                Close = minute.Value,
                Volume = candle.Volume + Math.Max(minute.Volume, 0)
            };
        }

        return candles;
    }

    // The 16:00 price closes the session, so it belongs to the candle before it.
    private static long BucketOf(long time, int seconds)
    {
        if (time / SECONDS_PER_MINUTE % MINUTES_PER_DAY == SESSION_CLOSE)
            time--;

        return time - (time % seconds);
    }

    private static bool IsSessionMinute(long time)
    {
        var minute = (int)(time / SECONDS_PER_MINUTE % MINUTES_PER_DAY);
        return time > 0 && minute is >= SESSION_OPEN and <= SESSION_CLOSE;
    }

    private async Task<Fetched<T>> GetInternalAsync<T>(
        string site,
        string url,
        JsonTypeInfo<T> info,
        LookupGate gate,
        Uri? referer = null)
        where T : class
    {
        if (!gate.TryEnter())
        {
            Log.Warning("Stock lookups at {Site} are paused or over their limit", site);
            return new(FetchStatus.Failed, null);
        }

        try
        {
            var data = await FinanceHttp.GetJsonAsync(httpFactory, url, info, referer);
            if (data is not null)
                return new(FetchStatus.Ok, data);

            gate.Pause();
            return new(FetchStatus.Failed, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The quotes of Yahoo answer 404 for an unknown symbol, so this is no reason to pause the lookups.
            return new(FetchStatus.Missing, null);
        }
        catch (JsonException ex)
        {
            SiteAnswer.LogUnreadable(site, ex);
            gate.Pause();
            return new(FetchStatus.Failed, null);
        }
        catch (Exception ex)
        {
            Log.Warning("{Site} request {Url} failed: {ErrorMessage}", site, url, ex.Message);
            gate.Pause();
            return new(FetchStatus.Failed, null);
        }
    }

    // Symbols are keys in capitals, with a dot before the class of a share (BRK.B).
    private static string Normalize(string symbol)
        => symbol.ToUpperInvariant().Replace('-', '.');

    private static bool IsStockOrEtf(string? type)
        => string.Equals(type, EQUITY, StringComparison.OrdinalIgnoreCase)
           || string.Equals(type, ETF, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? FromNewYorkInternal(long wallClock)
    {
        if (_newYork is null || wallClock <= 0)
            return null;

        var local = new DateTime(1970, 1, 1).AddSeconds(wallClock);
        return new DateTimeOffset(local, _newYork.GetUtcOffset(local));
    }

    private static TypedKey<StockQuote> QuoteKey(string symbol)
        => new($"stock:quote:{symbol}");

    private static TypedKey<bool> MissingKey(string symbol)
        => new($"stock:missing:{symbol}");

    private static TypedKey<StockMatch> SearchKey(string query)
        => new(string.Create(SEARCH_KEY_PREFIX.Length + query.Length,
            query,
            static (dst, src) =>
            {
                SEARCH_KEY_PREFIX.CopyTo(dst);
                src.AsSpan().ToLowerInvariant(dst[SEARCH_KEY_PREFIX.Length..]);
            }));
}
