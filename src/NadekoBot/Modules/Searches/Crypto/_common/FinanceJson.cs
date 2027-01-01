using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NadekoBot.Modules.Searches;

// The daily prices of query1.finance.yahoo.com, the oldest day first.
public sealed class YahooChartEnvelope
{
    [JsonPropertyName("chart")]
    public YahooChart? Chart { get; set; }
}

public sealed class YahooChart
{
    [JsonPropertyName("result")]
    public YahooChartResult[]? Result { get; set; }
}

public sealed class YahooChartResult
{
    [JsonPropertyName("meta")]
    public YahooMeta? Meta { get; set; }

    [JsonPropertyName("timestamp")]
    public long?[]? Timestamps { get; set; }

    [JsonPropertyName("indicators")]
    public YahooIndicators? Indicators { get; set; }
}

public sealed class YahooMeta
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    // EQUITY, ETF, MUTUALFUND, CRYPTOCURRENCY, ...
    [JsonPropertyName("instrumentType")]
    public string? InstrumentType { get; set; }

    [JsonPropertyName("fullExchangeName")]
    public string? Exchange { get; set; }

    [JsonPropertyName("longName")]
    public string? LongName { get; set; }

    [JsonPropertyName("shortName")]
    public string? ShortName { get; set; }

    [JsonPropertyName("gmtoffset")]
    public long? GmtOffset { get; set; }

    [JsonPropertyName("regularMarketTime")]
    public long? Time { get; set; }

    [JsonPropertyName("regularMarketPrice")]
    public double? Price { get; set; }

    [JsonPropertyName("regularMarketChangePercent")]
    public double? ChangePercent { get; set; }

    [JsonPropertyName("regularMarketVolume")]
    public double? Volume { get; set; }

    [JsonPropertyName("regularMarketDayLow")]
    public double? DayLow { get; set; }

    [JsonPropertyName("regularMarketDayHigh")]
    public double? DayHigh { get; set; }

    [JsonPropertyName("fiftyTwoWeekLow")]
    public double? YearLow { get; set; }

    [JsonPropertyName("fiftyTwoWeekHigh")]
    public double? YearHigh { get; set; }
}

public sealed class YahooIndicators
{
    [JsonPropertyName("quote")]
    public YahooCandles[]? Quote { get; set; }
}

// A day without trades has null in each list.
public sealed class YahooCandles
{
    [JsonPropertyName("open")]
    public double?[]? Open { get; set; }

    [JsonPropertyName("high")]
    public double?[]? High { get; set; }

    [JsonPropertyName("low")]
    public double?[]? Low { get; set; }

    [JsonPropertyName("close")]
    public double?[]? Close { get; set; }

    [JsonPropertyName("volume")]
    public double?[]? Volume { get; set; }
}

public sealed class YahooSearch
{
    [JsonPropertyName("quotes")]
    public YahooSearchItem?[]? Quotes { get; set; }
}

public sealed class YahooSearchItem
{
    [JsonPropertyName("symbol")]
    public string? Symbol { get; set; }

    // EQUITY, ETF, FUTURE, INDEX, ...
    [JsonPropertyName("quoteType")]
    public string? QuoteType { get; set; }

    [JsonPropertyName("longname")]
    public string? LongName { get; set; }

    [JsonPropertyName("shortname")]
    public string? ShortName { get; set; }
}

// The daily prices of charting.nasdaq.com, the oldest day first. A symbol without data gives {}.
public sealed class NasdaqDailyChart
{
    [JsonPropertyName("companyName")]
    public string? Company { get; set; }

    [JsonPropertyName("marketData")]
    public NasdaqDay[]? Days { get; set; }

    [JsonPropertyName("latestIntradayData")]
    public NasdaqDay? Latest { get; set; }
}

public struct NasdaqDay
{
    // "2026-12-31 16:00:00", the New York wall clock.
    [JsonPropertyName("Date")]
    [JsonConverter(typeof(NasdaqMinuteTimeConverter))]
    public long Time { get; set; }

    [JsonPropertyName("Open")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Open { get; set; }

    [JsonPropertyName("High")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double High { get; set; }

    [JsonPropertyName("Low")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Low { get; set; }

    [JsonPropertyName("Close")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Close { get; set; }

    [JsonPropertyName("Volume")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Volume { get; set; }

    // Only the latest session has the change.
    [JsonPropertyName("Change")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Change { get; set; }

    [JsonPropertyName("PctChange")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double ChangePercent { get; set; }
}

// The minute prices of the last sessions from charting.nasdaq.com, the oldest first. A symbol without data gives {}.
public sealed class NasdaqMinuteChart
{
    [JsonPropertyName("marketData")]
    public NasdaqMinute[]? MarketData { get; set; }
}

public struct NasdaqMinute
{
    // "2026-11-20 09:30:00", the New York wall clock.
    [JsonPropertyName("Date")]
    [JsonConverter(typeof(NasdaqMinuteTimeConverter))]
    public long Time { get; set; }

    [JsonPropertyName("Value")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Value { get; set; }

    [JsonPropertyName("Volume")]
    [JsonConverter(typeof(NasdaqNumberConverter))]
    public double Volume { get; set; }
}

public sealed class CmcHistoryEnvelope
{
    [JsonPropertyName("data")]
    public CmcHistoryData? Data { get; set; }
}

public sealed class CmcHistoryData
{
    [JsonPropertyName("quotes")]
    public CmcHistoryItem[]? Quotes { get; set; }
}

public struct CmcHistoryItem
{
    [JsonPropertyName("timeOpen")]
    public DateTimeOffset TimeOpen { get; set; }

    [JsonPropertyName("quote")]
    public CmcOhlcv Quote { get; set; }
}

// Volume is the volume of the 24 hours before the end of the interval.
public struct CmcOhlcv
{
    [JsonPropertyName("open")]
    public double Open { get; set; }

    [JsonPropertyName("high")]
    public double High { get; set; }

    [JsonPropertyName("low")]
    public double Low { get; set; }

    [JsonPropertyName("close")]
    public double Close { get; set; }

    [JsonPropertyName("volume")]
    public double Volume { get; set; }
}

public readonly record struct PriceRange(double Low, double High)
{
    public PriceRange? OrNull()
        => Low > 0 && High >= Low && double.IsFinite(High) ? this : null;
}

// Gives 0 for a value which is not a number.
public sealed class NasdaqNumberConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
            return reader.TryGetDouble(out var number) && double.IsFinite(number) ? number : 0;

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            reader.Skip();

        return 0;
    }

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

// Reads "2026-11-20 09:30:00" as the unix time in seconds of that clock in UTC. Other text gives 0.
public sealed class NasdaqMinuteTimeConverter : JsonConverter<long>
{
    private const int MAX_LENGTH = 64;
    private const string FORMAT = "yyyy-MM-dd HH:mm:ss";

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
            return 0;
        }

        if (reader.TokenType != JsonTokenType.String
            || (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) > MAX_LENGTH)
            return 0;

        Span<char> text = stackalloc char[MAX_LENGTH];
        var length = reader.CopyString(text);
        return DateTime.TryParseExact(text[..length],
            FORMAT,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var time)
            ? new DateTimeOffset(time, TimeSpan.Zero).ToUnixTimeSeconds()
            : 0;
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
        => writer.WriteStringValue(DateTimeOffset.FromUnixTimeSeconds(value).ToString(FORMAT, CultureInfo.InvariantCulture));
}

[JsonSerializable(typeof(YahooChartEnvelope))]
[JsonSerializable(typeof(YahooSearch))]
[JsonSerializable(typeof(NasdaqDailyChart))]
[JsonSerializable(typeof(NasdaqMinuteChart))]
[JsonSerializable(typeof(CmcHistoryEnvelope))]
public sealed partial class FinanceJsonContext : JsonSerializerContext
{
}
