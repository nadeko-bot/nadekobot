using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Music;

namespace NadekoBot.Modules.Searches.Common.StreamNotifications.Providers;

// Reads one YouTube link with yt-dlp; channelRoot reads the channel page instead of its Live tab.
public delegate Task<YtdlRun> YtdlLiveRunner(string url, bool channelRoot);

public enum YtdlLiveKind
{
    Ok,
    NoStreamsTab,
    Missing,
    Blocked,
    NotInstalled,
    Failed
}

public sealed record YtdlLiveTab(
    YtdlLiveKind Kind,
    string? ChannelId = null,
    string? Name = null,
    string? Avatar = null,
    string? LiveVideoId = null,
    string? LiveTitle = null,
    int Viewers = 0,
    bool HasUpcoming = false,
    DateTime? LastStreamAt = null,
    string? Error = null);

public readonly record struct YtdlLiveResult(string Id, StreamData? Data, bool Missing);

// YouTube live checks for a self-hosted bot without an Invidious instance or a music service. Like the music service,
// it reads the Live tab of each channel with yt-dlp, and checks a channel again only when it is due.
public sealed partial class YtdlLiveChecker
{
    public const int MAX_PER_ROUND = 4;
    public const int LIVE_SCAN = 10;
    public const int MAX_JITTER_SECONDS = 60;

    public static readonly TimeSpan LiveRecheck = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ActiveRecheck = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan QuietRecheck = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan FailedRecheck = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(30);

    private const int TRACK_PROCESSES = 2;
    private const int MAX_NAME_LENGTH = 100;
    private const int MAX_ERROR_LENGTH = 200;
    private const string YOUTUBE = "https://www.youtube.com/";

    // Short, because the check loop of every platform waits for the slowest round.
    private static readonly TimeSpan _runTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _lookupWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _trackWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _activeWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan _failureLogInterval = TimeSpan.FromMinutes(10);

    private readonly YtdlLiveRunner _run;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _trackSlots = new(TRACK_PROCESSES);
    private readonly SemaphoreSlim _lookupSlot = new(1);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _due = new(StringComparer.Ordinal);
    private DateTime _pausedUntil;
    private DateTime _lastFailureLog;

    public YtdlLiveChecker(YtdlLiveRunner run, TimeProvider? time = null)
    {
        _run = run;
        _time = time ?? TimeProvider.System;
    }

    // Null on a managed bot: bots of a host share its IP, so only the host's music service checks YouTube for them.
    public static YtdlLiveChecker? CreateFor(BotPolicy policy, PublicOnlyProxy proxy)
    {
        if (policy.Managed)
            return null;

        var tab = new YtdlOperation(
        [
            "-4", "--no-warnings", "--encoding", "UTF8", "--flat-playlist", "-J",
            "--playlist-end", LIVE_SCAN.ToString(CultureInfo.InvariantCulture),
            "--extractor-args", "youtubetab:approximate_date", "--"
        ], policy, proxy);

        var root = new YtdlOperation(
        [
            "-4", "--no-warnings", "--encoding", "UTF8", "--flat-playlist", "-J", "--playlist-items", "0", "--"
        ], policy, proxy);

        return new((url, channelRoot) => (channelRoot ? root : tab).RunAsync([url], _runTimeout));
    }

    private DateTime Now
        => _time.GetUtcNow().UtcDateTime;

    public bool IsPaused
    {
        get
        {
            lock (_lock)
                return Now < _pausedUntil;
        }
    }

    // The state of the due channels among the followed ones. A channel which is not due gives no news.
    public async Task<List<YtdlLiveResult>> CheckAsync(IReadOnlyCollection<string> channelIds)
    {
        var now = Now;
        List<string> due;
        lock (_lock)
        {
            if (now < _pausedUntil)
                return [];

            var followed = new HashSet<string>(channelIds, StringComparer.Ordinal);
            foreach (var id in _due.Keys.Where(x => !followed.Contains(x)).ToList())
                _due.Remove(id);

            due = followed.Where(id => !_due.TryGetValue(id, out var at) || at <= now)
                          .OrderBy(id => _due.GetValueOrDefault(id))
                          .Take(MAX_PER_ROUND)
                          .ToList();
        }

        var checks = await Task.WhenAll(due.Select(CheckOneAsync));
        var results = new List<YtdlLiveResult>(checks.Length);
        foreach (var check in checks)
        {
            if (check is { } r)
                results.Add(r);
        }

        return results;
    }

    private async Task<YtdlLiveResult?> CheckOneAsync(string id)
    {
        if (!await _trackSlots.WaitAsync(_trackWait))
            return null;

        YtdlLiveTab tab;
        try
        {
            // An earlier check of this round can have found a block.
            if (IsPaused)
                return null;

            tab = Read(await _run(YouTubeProvider.CHANNEL_URL + id + "/streams", false));
        }
        catch (Exception ex)
        {
            // The loop checks every platform together, so one failed process must not stop the others.
            Log.Warning(ex, "yt-dlp could not check the YouTube channel {Channel}", id);
            tab = new(YtdlLiveKind.Failed, Error: "exception");
        }
        finally
        {
            _trackSlots.Release();
        }

        var now = Now;
        switch (tab.Kind)
        {
            case YtdlLiveKind.Ok:
                Schedule(id, NextCheck(tab, now), now);
                return new(id, ToStreamData(id, tab), false);
            case YtdlLiveKind.NoStreamsTab:
                Schedule(id, QuietRecheck, now);
                return new(id, ToStreamData(id, tab), false);
            case YtdlLiveKind.Missing:
                Schedule(id, QuietRecheck, now);
                return new(id, null, true);
            default:
                OnFailure(id, tab, now);
                Schedule(id, FailedRecheck, now);
                return null;
        }
    }

    // A lookup has its own process slot, so commands cannot starve the checks of followed channels.
    public async Task<StreamLookup> LookupAsync(string url)
    {
        if (ChannelUrlOf(url) is not { } channelUrl)
            return StreamLookup.NotFound;

        if (IsPaused || !await _lookupSlot.WaitAsync(_lookupWait))
            return StreamLookup.Unavailable;

        YtdlLiveTab tab;
        try
        {
            tab = Read(await _run(channelUrl + "/streams", false));
            if (tab.Kind == YtdlLiveKind.NoStreamsTab)
                tab = Read(await _run(channelUrl, true));
        }
        finally
        {
            _lookupSlot.Release();
        }

        switch (tab.Kind)
        {
            case YtdlLiveKind.Ok when tab.ChannelId is { } id:
                var data = ToStreamData(id, tab);
                if (string.IsNullOrWhiteSpace(data.Name))
                    data.Name = id;

                return StreamLookup.Found(data);
            case YtdlLiveKind.Missing:
                return StreamLookup.NotFound;
            default:
                OnFailure(channelUrl, tab, Now);
                return StreamLookup.Unavailable;
        }
    }

    public static TimeSpan NextCheck(YtdlLiveTab tab, DateTime now)
    {
        if (tab.LiveVideoId is not null)
            return LiveRecheck;

        if (tab.HasUpcoming || (tab.LastStreamAt is { } last && now - last <= _activeWindow))
            return ActiveRecheck;

        return QuietRecheck;
    }

    private void Schedule(string id, TimeSpan after, DateTime now)
    {
        // The jitter spreads channels which were added together over time.
        var at = now + after + TimeSpan.FromSeconds(Random.Shared.Next(MAX_JITTER_SECONDS + 1));
        lock (_lock)
            _due[id] = at;
    }

    private void OnFailure(string what, YtdlLiveTab tab, DateTime now)
    {
        if (tab.Kind is YtdlLiveKind.Blocked or YtdlLiveKind.NotInstalled)
        {
            lock (_lock)
            {
                if (now < _pausedUntil)
                    return;

                _pausedUntil = now + Pause;
            }

            if (tab.Kind == YtdlLiveKind.NotInstalled)
            {
                Log.Warning("The bot cannot start yt-dlp ({Error}), so it cannot check YouTube streams. "
                            + "Install yt-dlp, or set invidiousInstances in data/searches.yml. The bot tries again in {Minutes} minutes",
                    tab.Error,
                    Pause.TotalMinutes);
            }
            else
            {
                Log.Warning("YouTube refused yt-dlp ({Error}), so the bot pauses YouTube stream checks for {Minutes} minutes. "
                            + "A cookies file in data/ytcookies.txt can help",
                    tab.Error,
                    Pause.TotalMinutes);
            }

            return;
        }

        lock (_lock)
        {
            if (now - _lastFailureLog < _failureLogInterval)
                return;

            _lastFailureLog = now;
        }

        Log.Warning("yt-dlp could not read the YouTube channel {Channel}: {Error}", what, tab.Error ?? "no answer");
    }

    // The channel link from checked parts, so yt-dlp never gets text which a member typed.
    public static string? ChannelUrlOf(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.Host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com"))
            return null;

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var first = Uri.UnescapeDataString(parts[0]);
        if (first.Equals("channel", StringComparison.OrdinalIgnoreCase))
            return parts.Length > 1 && MusicServiceClient.IsChannelId(parts[1]) ? YouTubeProvider.CHANNEL_URL + parts[1] : null;

        if (first.StartsWith('@'))
            return NamedUrlInternal("@", first[1..]);

        if (parts.Length > 1
            && (first.Equals("c", StringComparison.OrdinalIgnoreCase) || first.Equals("user", StringComparison.OrdinalIgnoreCase)))
            return NamedUrlInternal(first.ToLowerInvariant() + "/", Uri.UnescapeDataString(parts[1]));

        return null;
    }

    // At least one letter or digit, so a name of dots cannot become a path segment such as "..".
    [GeneratedRegex(@"^(?=.*[\p{L}\p{N}])[\p{L}\p{N}._-]{1,100}\z")]
    private static partial Regex NameRegex();

    private static string? NamedUrlInternal(string prefix, string name)
        => NameRegex().IsMatch(name) ? YOUTUBE + prefix + Uri.EscapeDataString(name) : null;

    [GeneratedRegex("does not exist|been terminated|account has been|HTTP Error 404", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingRegex();

    [GeneratedRegex(" - (Videos|Live|Home|Shorts)$")]
    private static partial Regex TabTitleRegex();

    public static YtdlLiveTab Read(YtdlRun run)
    {
        switch (run.Status)
        {
            case YtdlRunStatus.Ok:
                return ParseInternal(run.Stdout);
            case YtdlRunStatus.NotInstalled:
                return new(YtdlLiveKind.NotInstalled, Error: LastLineInternal(run.Stderr) ?? "not found");
            case YtdlRunStatus.TimedOut:
                return new(YtdlLiveKind.Failed, Error: "timed out");
            case YtdlRunStatus.Refused:
                return new(YtdlLiveKind.Failed, Error: "the address check or the proxy refused the run");
        }

        var err = run.Stderr;
        var error = LastLineInternal(err);
        if (err.Contains("does not have a streams tab", StringComparison.OrdinalIgnoreCase))
            return new(YtdlLiveKind.NoStreamsTab);

        if (YoutubeStats.Classify(err, false).Outcome is YoutubeOutcome.BotCheck or YoutubeOutcome.RateLimited
            or YoutubeOutcome.Forbidden)
            return new(YtdlLiveKind.Blocked, Error: error);

        if (MissingRegex().IsMatch(err))
            return new(YtdlLiveKind.Missing);

        return new(YtdlLiveKind.Failed, Error: error);
    }

    private static string? LastLineInternal(string text)
    {
        var line = text.AsSpan().TrimEnd();
        var nl = line.LastIndexOf('\n');
        if (nl >= 0)
            line = line[(nl + 1)..];

        line = line.Trim();
        if (line.IsEmpty)
            return null;

        return line.Length > MAX_ERROR_LENGTH ? line[..MAX_ERROR_LENGTH].ToString() : line.ToString();
    }

    private static YtdlLiveTab ParseInternal(string stdout)
    {
        TabJson? o;
        try
        {
            o = JsonSerializer.Deserialize<TabJson>(stdout);
        }
        catch (JsonException ex)
        {
            SiteAnswer.LogUnreadable("yt-dlp", ex);
            return new(YtdlLiveKind.Failed, Error: "unreadable answer");
        }

        if (o is null)
            return new(YtdlLiveKind.Failed, Error: "empty answer");

        var channelId = MusicServiceClient.IsChannelId(o.ChannelId) ? o.ChannelId
            : MusicServiceClient.IsChannelId(o.Id) ? o.Id
            : null;

        string? liveId = null, liveTitle = null;
        var viewers = 0;
        var upcoming = false;
        DateTime? last = null;
        foreach (var e in o.Entries ?? [])
        {
            if (e?.Id is not { } videoId || !MusicServiceClient.IsVideoId(videoId))
                continue;

            switch (e.LiveStatus)
            {
                case "is_live" when liveId is null:
                    liveId = videoId;
                    liveTitle = e.Title;
                    viewers = e.ConcurrentViewCount is >= 0 and <= int.MaxValue ? (int)e.ConcurrentViewCount.Value : 0;
                    break;
                case "is_upcoming":
                    upcoming = true;
                    break;
                // Year 3000, so a wrong number cannot overflow the date.
                case "was_live" when e.Timestamp is > 0 and < 32_503_680_000:
                    var at = DateTimeOffset.FromUnixTimeSeconds((long)e.Timestamp.Value).UtcDateTime;
                    if (last is null || at > last)
                        last = at;
                    break;
            }
        }

        return new(YtdlLiveKind.Ok,
            channelId,
            NameInternal(o),
            AvatarInternal(o),
            liveId,
            liveTitle,
            viewers,
            upcoming,
            last);
    }

    private static string? NameInternal(TabJson o)
    {
        var name = !string.IsNullOrWhiteSpace(o.Channel) ? o.Channel
            : !string.IsNullOrWhiteSpace(o.Uploader) ? o.Uploader
            : !string.IsNullOrWhiteSpace(o.Title) ? TabTitleRegex().Replace(o.Title, string.Empty)
            : null;

        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;

        return name.Length > MAX_NAME_LENGTH ? name[..MAX_NAME_LENGTH] : name;
    }

    // The avatar at 240 pixels; yt-dlp gives its full size (=s0) as avatar_uncropped.
    private static string? AvatarInternal(TabJson o)
    {
        foreach (var t in o.Thumbnails ?? [])
        {
            if (t?.Id != "avatar_uncropped" || t.Url is not { } url)
                continue;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return null;

            return url.EndsWith("=s0", StringComparison.Ordinal) ? url[..^3] + "=s240" : url;
        }

        return null;
    }

    private static StreamData ToStreamData(string id, YtdlLiveTab tab)
    {
        var live = tab.LiveVideoId;
        return new()
        {
            StreamType = FollowedStream.FType.Youtube,
            UniqueName = id,
            Name = tab.Name ?? string.Empty,
            AvatarUrl = tab.Avatar,
            IsLive = live is not null,
            Game = YouTubeProvider.LIVE_GAME,
            Title = live is null ? null : tab.LiveTitle,
            Preview = live is null ? null : $"https://i.ytimg.com/vi/{live}/hqdefault.jpg",
            Viewers = live is null ? 0 : tab.Viewers,
            StreamUrl = live is null ? YouTubeProvider.CHANNEL_URL + id : YouTubeProvider.WATCH_URL + live
        };
    }

    private sealed class TabJson
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("channel_id")]
        public string? ChannelId { get; init; }

        [JsonPropertyName("channel")]
        public string? Channel { get; init; }

        [JsonPropertyName("uploader")]
        public string? Uploader { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("thumbnails")]
        public List<ThumbnailJson?>? Thumbnails { get; init; }

        [JsonPropertyName("entries")]
        public List<EntryJson?>? Entries { get; init; }
    }

    private sealed class ThumbnailJson
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("url")]
        public string? Url { get; init; }
    }

    private sealed class EntryJson
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("title")]
        public string? Title { get; init; }

        [JsonPropertyName("live_status")]
        public string? LiveStatus { get; init; }

        [JsonPropertyName("concurrent_view_count")]
        public double? ConcurrentViewCount { get; init; }

        [JsonPropertyName("timestamp")]
        public double? Timestamp { get; init; }
    }
}
