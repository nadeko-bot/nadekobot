using NadekoBot.Db.Models;
using NadekoBot.Modules.Music;
using NadekoBot.Modules.Searches.Common.StreamNotifications.Providers;

namespace NadekoBot.Modules.Searches.Common.StreamNotifications;

public class NotifChecker
{
    public event Func<List<StreamData>, Task> OnStreamsOffline = _ => Task.CompletedTask;
    public event Func<List<StreamData>, Task> OnStreamsOnline = _ => Task.CompletedTask;

    private readonly IReadOnlyDictionary<FollowedStream.FType, Provider> _streamProviders;
    // Only the check loop uses it.
    private readonly HashSet<StreamDataKey> _offlineBuffer = new();
    private readonly ConcurrentDictionary<StreamDataKey, StreamData?> _cache = new();
    private readonly TimeProvider _time;

    public NotifChecker(
        IHttpClientFactory httpClientFactory,
        IBotCredsProvider credsProvider,
        SearchesConfigService scs,
        MusicServiceClient music,
        BotPolicy policy,
        PublicOnlyProxy proxy)
        : this([
            new TwitchHelixProvider(httpClientFactory, credsProvider),
            new PicartoProvider(httpClientFactory),
            new TrovoProvider(httpClientFactory, credsProvider),
            new YouTubeProvider(httpClientFactory, scs, music, YtdlLiveChecker.CreateFor(policy, proxy)),
            new TikTokProvider(httpClientFactory, music)
        ])
    {
    }

    public NotifChecker(IReadOnlyList<Provider> providers, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        var map = new Dictionary<FollowedStream.FType, Provider>(providers.Count);
        foreach (var p in providers)
        {
            p.Time = _time;
            map[p.Platform] = p;
        }

        _streamProviders = map;
    }

    // gets all streams which have been failing for more than the provided timespan
    public IEnumerable<StreamDataKey> GetFailingStreams(TimeSpan duration, bool remove = false)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var toReturn = _streamProviders
            .SelectMany(prov => prov.Value
                .FailingStreams
                .Where(fs => now - fs.Value > duration)
                .Select(fs => new StreamDataKey(prov.Value.Platform, fs.Key)))
            .ToList();

        if (remove)
        {
            foreach (var toBeRemoved in toReturn)
                _streamProviders[toBeRemoved.Type].ClearErrorsFor(toBeRemoved.Name);
        }

        return toReturn;
    }

    public Task RunAsync()
        => Task.Run(async () =>
        {
            while (true)
            {
                // The wait starts with the check, so a slow platform does not delay the next check of the others.
                var delay = Task.Delay(30_000);
                try
                {
                    var allStreamData = GetAllData();

                    var oldStreamDataDict = allStreamData
                        // group by type
                        .GroupBy(entry => entry.Key.Type)
                        .ToDictionary(entry => entry.Key,
                            entry => entry.AsEnumerable()
                                .ToDictionary(x => x.Key.Name, x => x.Value, StringComparer.OrdinalIgnoreCase));

                    var newStreamData = await oldStreamDataDict
                        .Select(async x =>
                        {
                            // get all stream data for the streams of this type
                            if (_streamProviders.TryGetValue(x.Key,
                                    out var provider))
                            {
                                return await provider.GetStreamDataAsync(x.Value
                                    .Select(entry => entry.Key)
                                    .ToList());
                            }

                            // this means there's no provider for this stream data, (and there was before?)
                            return [];
                        })
                        .WhenAll();

                    var newlyOnline = new List<StreamData>();
                    var newlyOffline = new List<StreamData>();
                    ApplyCheck(newStreamData.SelectMany(static x => x), newlyOnline, newlyOffline);

                    var tasks = new List<Task> { delay };

                    if (newlyOnline.Count > 0)
                        tasks.Add(OnStreamsOnline(newlyOnline));

                    if (newlyOffline.Count > 0)
                        tasks.Add(OnStreamsOffline(newlyOffline));

                    await Task.WhenAll(tasks);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error getting stream notifications: {ErrorMessage}", ex.Message);
                    await Task.Delay(15_000);
                }
            }
        });

    // Compares the answers of one check with the last data, stores them, and collects the streams which went online
    // or offline. Only this loop writes data, so the cache holds the same values as the snapshot taken before the check.
    public void ApplyCheck(IEnumerable<StreamData> newStreamData, List<StreamData> newlyOnline, List<StreamData> newlyOffline)
    {
        foreach (var newData in newStreamData)
        {
            var key = newData.CreateKey();
            _cache.TryGetValue(key, out var oldData);

            // A platform can leave out the name and avatar (YouTube does for an offline channel); keep the last ones.
            if (string.IsNullOrWhiteSpace(newData.Name))
                newData.Name = string.IsNullOrWhiteSpace(oldData?.Name) ? newData.UniqueName : oldData.Name;
            if (string.IsNullOrWhiteSpace(newData.AvatarUrl))
                newData.AvatarUrl = oldData?.AvatarUrl;

            if (oldData is null)
            {
                AddLastData(key, newData, true);
                continue;
            }

            // fill with last known game in case it's empty
            if (string.IsNullOrWhiteSpace(newData.Game))
                newData.Game = oldData.Game;

            AddLastData(key, newData, true);

            // Twitch sometimes answers offline shortly after a stream starts (online -> offline -> online), so a
            // stream must be offline in two checks in a row before its followers get the offline alert.
            if (!newData.IsLive && _offlineBuffer.Remove(key))
                newlyOffline.Add(newData);
            else if (newData.IsLive != oldData.IsLive)
            {
                if (newData.IsLive)
                {
                    _offlineBuffer.Remove(key);
                    newlyOnline.Add(newData);
                }
                else
                {
                    _offlineBuffer.Add(key);
                }
            }
        }
    }

    public bool AddLastData(StreamDataKey key, StreamData? data, bool replace)
    {
        if (replace)
        {
            _cache[key] = data;
            return true;
        }

        return _cache.TryAdd(key, data);
    }

    public void DeleteLastData(StreamDataKey key)
        => _cache.TryRemove(key, out _);

    public Dictionary<StreamDataKey, StreamData?> GetAllData()
        => _cache.ToDictionary(x => x.Key, x => x.Value);

    public async Task<StreamData?> GetStreamDataByUrlAsync(string url)
        => (await LookupByUrlAsync(url)).Data;

    public async Task<StreamLookup> LookupByUrlAsync(string url)
    {
        foreach (var (_, provider) in _streamProviders)
        {
            if (!await provider.IsValidUrl(url))
                continue;

            try
            {
                return await provider.LookupByUrlAsync(url) with { Platform = provider.Platform };
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to look up a {Platform} stream", provider.Platform);
                return StreamLookup.Unavailable with { Platform = provider.Platform };
            }
        }

        return new(StreamLookupStatus.Unsupported, null);
    }

    /// <summary>
    ///     Return currently available stream data, get new one if none available, and start tracking the stream.
    /// </summary>
    /// <param name="url">Url of the stream</param>
    /// <returns>Stream data, if any</returns>
    public async Task<StreamData?> TrackStreamByUrlAsync(string url)
    {
        var data = await GetStreamDataByUrlAsync(url);
        EnsureTracked(data);
        return data;
    }

    /// <summary>
    ///     Make sure a stream is tracked using its stream data.
    /// </summary>
    /// <param name="data">Data to try to track if not already tracked</param>
    /// <returns>Whether it's newly added</returns>
    private bool EnsureTracked(StreamData? data)
    {
        // something failed, don't add anything to cache
        if (data is null)
            return false;

        // if stream is found, add it to the cache for tracking only if it doesn't already exist
        // because stream will be checked and events will fire in a loop. We don't want to override old state
        return AddLastData(data.CreateKey(), data, false);
    }

    public void UntrackStreamByKey(in StreamDataKey key)
        => DeleteLastData(key);
}
