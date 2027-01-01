using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Discord.Net.Rest;

namespace NadekoBot.Common.Fluxer;

/// <summary>Sends the requests of Discord.Net to a Fluxer server, and keeps to the limits of that server.</summary>
public sealed partial class FluxerRestClient(IRestClient inner, FluxerIdMap ids, FluxerJson json) : IRestClient
{
    private const long CLEANUP_INTERVAL_MS = 60_000;

    private static readonly Queue _queue = new(20, TimeSpan.FromSeconds(10));

    // The bot bans a list of members in one step, and a refused ban is a member who stays.
    private static readonly Queue _banQueue = new(5_000, TimeSpan.FromHours(1));

    // In a wave of spam, the filters delete more messages than Fluxer takes at once.
    private static readonly Queue _deleteQueue = new(500, TimeSpan.FromSeconds(60));

    // When many members join at once, each one waits for the sticky roles and the automatic roles.
    private static readonly Queue _roleQueue = new(2_000, TimeSpan.FromMinutes(5));

    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private long _globalFreeAt;
    private long _nextCleanupAt;

    public void SetHeader(string key, string value)
        => inner.SetHeader(key, value);

    public void SetCancelToken(CancellationToken cancelToken)
        => inner.SetCancelToken(cancelToken);

    public void Dispose()
        => inner.Dispose();

    public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false,
        string? reason = null, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
    {
        var path = ids.TextToFluxer(endpoint);
        if (method == "GET" && OneRoleRegex().Match(path) is { Success: true } role)
            return GetRoleAsync(role.Groups[1].Value, role.Groups[2].Value, cancelToken);

        if (method == "GET" && MemberSearchRegex().Match(path) is { Success: true } search)
            return SearchMembersAsync(search.Groups[1].Value, search.Groups[2].Value, cancelToken);

        if (method == "GET" && reason == WITH_BANNER && OneUserRegex().IsMatch(path))
            return GetUserWithBannerAsync(path, cancelToken);

        return SendReactionAsync(path,
            x => LimitAsync(method, x, headerOnly, cancelToken, true,
                () => inner.SendAsync(method, x, cancelToken, headerOnly, reason, requestHeaders)));
    }

    public async Task<RestResponse> SendAsync(string method, string endpoint, string body, CancellationToken cancelToken,
        bool headerOnly = false, string? reason = null, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
    {
        var path = ids.TextToFluxer(endpoint);
        var (text, withoutReply) = TranslateBody(method, path, body);

        // The bot takes away the buttons of a message this way. Fluxer has none, and refuses an empty change.
        if (text == EMPTY_BODY && method == "PATCH" && MessageRegex().IsMatch(path))
            return await SendAsync("GET", endpoint, cancelToken, headerOnly, reason, requestHeaders);

        var response = await LimitAsync(method, path, headerOnly, cancelToken, true,
            () => inner.SendAsync(method, path, text, cancelToken, headerOnly, reason, requestHeaders));

        if (method == "POST" && response.StatusCode == HttpStatusCode.OK && NewRoleRegex().IsMatch(path))
            return await FinishRoleAsync(path, text, response, cancelToken, reason);

        if (method == "PATCH" && response.StatusCode == HttpStatusCode.OK && OwnMemberRegex().Match(path) is { Success: true } own)
            return await CheckOwnProfileAsync(own.Groups[1].Value, text, response, cancelToken);

        // Fluxer always refuses a reply to a deleted message. The bot asks for a normal message then.
        if (response.StatusCode != HttpStatusCode.NotFound || withoutReply is null || !IsUnknownMessage(response))
            return response;

        return await LimitAsync(method, path, headerOnly, cancelToken, true,
            () => inner.SendAsync(method, path, withoutReply, cancelToken, headerOnly, reason, requestHeaders));
    }

    public async Task<RestResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams,
        CancellationToken cancelToken, bool headerOnly = false, string? reason = null,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
    {
        var path = ids.TextToFluxer(endpoint);
        if (method == "POST" && NewStickerRegex().IsMatch(path))
            return await SendAsync(method, endpoint, await StickerBodyAsync(multipartParams, cancelToken), cancelToken, headerOnly, reason, requestHeaders);

        var parts = multipartParams.ToDictionary(StringComparer.Ordinal);
        string? withoutReply = null;
        if (parts.GetValueOrDefault(BODY_PART) is string body)
            (parts[BODY_PART], withoutReply) = TranslateBody(method, path, body);

        foreach (var (key, part) in multipartParams)
        {
            if (part is not string)
                parts[key] = WithFluxerFileName(part);
        }

        // Discord.Net starts each file again from its first byte, when the file can do that.
        var canResend = parts.Values.All(static x => x is string || FileOf(x) is { CanSeek: true });
        var response = await LimitAsync(method, path, headerOnly, cancelToken, canResend,
            () => inner.SendAsync(method, path, parts, cancelToken, headerOnly, reason, requestHeaders));

        if (response.StatusCode != HttpStatusCode.NotFound || withoutReply is null || !canResend || !IsUnknownMessage(response))
            return response;

        parts[BODY_PART] = withoutReply;
        return await LimitAsync(method, path, headerOnly, cancelToken, true,
            () => inner.SendAsync(method, path, parts, cancelToken, headerOnly, reason, requestHeaders));
    }

    // Fluxer ignores these two options when it makes a role. It takes them in a change of the role.
    private async Task<RestResponse> FinishRoleAsync(string path, string body, RestResponse created, CancellationToken cancel, string? reason)
    {
        var options = new JsonObject();
        var wanted = JsonNode.Parse(body);
        foreach (var name in new[] { "hoist", "mentionable" })
        {
            if (wanted?[name] is JsonValue value && value.TryGetValue(out bool on) && on)
                options[name] = true;
        }

        if (options.Count == 0)
            return created;

        var role = JsonNode.Parse(created.Stream);
        created.Stream.Position = 0;
        if (!FluxerJson.TryReadId(role?["id"], out var id))
            return created;

        try
        {
            var changed = await SendAsync("PATCH", $"{path}/{id}", FluxerJson.Write(options), cancel, false, reason);
            if (changed.StatusCode == HttpStatusCode.OK)
                return changed;

            Log.Warning("Could not set the options of a new Fluxer role: {Status}", (int)changed.StatusCode);
        }
        catch (HttpException ex)
        {
            Log.Warning("Could not set the options of a new Fluxer role: {Status}", (int)ex.HttpCode);
        }

        // The role exists, so an error here would make the caller create it a second time.
        return created;
    }

    private (string Text, string? WithoutReply) TranslateBody(string method, string path, string body)
    {
        // A text which was cut inside an emoji is not valid. The bytes have a replacement for it, and the parser refuses the text.
        if (JsonNode.Parse(Encoding.UTF8.GetBytes(body)) is not { } node)
            return (body, null);

        json.ToFluxer(node);
        if (node is not JsonObject msg)
            return (FluxerJson.Write(node), null);

        FixMentions(msg);
        FixSpoilers(msg);
        msg.Remove("components");
        if (method == "PATCH")
            FixChange(path, msg);

        string? withoutReply = null;
        if (msg["message_reference"] is JsonObject reply
            && reply["fail_if_not_exists"] is JsonValue fail
            && fail.TryGetValue(out bool mustExist)
            && !mustExist)
        {
            var copy = msg.DeepClone().AsObject();
            copy.Remove("message_reference");
            withoutReply = FluxerJson.Write(copy);
        }

        return (FluxerJson.Write(msg), withoutReply);
    }

    // Fluxer refuses a null list, refuses a general rule together with a list, and pings the author of a message in a reply.
    private static void FixMentions(JsonObject msg)
    {
        if (msg["allowed_mentions"] is not JsonObject allowed)
            return;

        allowed.TryAdd("replied_user", false);
        if (allowed["replied_user"] is null)
            allowed["replied_user"] = false;

        var rules = (allowed["parse"] as JsonArray)?.Select(static x => x?.ToString()).ToHashSet(StringComparer.Ordinal) ?? [];
        var users = allowed["users"] as JsonArray;
        var roles = allowed["roles"] as JsonArray;
        if (rules.Count == 0 || (users is null or { Count: 0 } && roles is null or { Count: 0 }))
        {
            allowed["parse"] ??= new JsonArray();
            if (users is null)
                allowed.Remove("users");
            if (roles is null)
                allowed.Remove("roles");
            return;
        }

        if (rules.Contains("everyone"))
        {
            allowed["parse"] = new JsonArray("everyone");
            allowed.Remove("users");
            allowed.Remove("roles");
            return;
        }

        var content = msg["content"]?.ToString() ?? string.Empty;
        allowed["parse"] = new JsonArray();
        if (rules.Contains("users"))
            allowed["users"] = Mentioned(UserMentionRegex(), content);
        if (rules.Contains("roles"))
            allowed["roles"] = Mentioned(RoleMentionRegex(), content);
    }

    private static JsonArray Mentioned(Regex regex, string content)
        => new(regex.Matches(content)
            .Select(static x => x.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Take(100)
            .Select(static x => (JsonNode?)x)
            .ToArray());

    private async Task<RestResponse> LimitAsync(string method, string path, bool headerOnly, CancellationToken cancel, bool canResend,
        Func<Task<RestResponse>> send)
    {
        RemoveIdleBuckets();

        var isCommand = FluxerCommand.Current is not null;
        var queue = QueueOf(method, path, isCommand);
        var bucket = EnterBucket(BucketKey(method, path), isCommand, queue.Places);
        try
        {
            var giveUpAt = Environment.TickCount64 + (long)queue.MaxWait.TotalMilliseconds;
            if (isCommand)
                return await SendInTurnAsync();

            if (!await bucket.BackgroundTurn.WaitAsync(queue.MaxWait, cancel))
                throw LimitReached();

            try
            {
                return await SendInTurnAsync();
            }
            finally
            {
                bucket.BackgroundTurn.Release();
            }

            async Task<RestResponse> SendInTurnAsync()
            {
                var timeLeft = Math.Max(0, giveUpAt - Environment.TickCount64);
                if (!await bucket.Turn.WaitAsync(TimeSpan.FromMilliseconds(timeLeft), cancel))
                    throw LimitReached();

                try
                {
                    return await SendWithinLimitAsync(method, path, headerOnly, cancel, canResend, send, bucket, giveUpAt);
                }
                finally
                {
                    bucket.Turn.Release();
                }
            }
        }
        finally
        {
            bucket.Leave(isCommand);
        }
    }

    private async Task<RestResponse> SendWithinLimitAsync(string method, string path, bool headerOnly, CancellationToken cancel,
        bool canResend, Func<Task<RestResponse>> send, Bucket bucket, long giveUpAt)
    {
        while (true)
        {
            var freeAt = Math.Max(bucket.FreeAt, Volatile.Read(ref _globalFreeAt));
            if (freeAt > giveUpAt)
                throw LimitReached();

            var wait = freeAt - Environment.TickCount64;
            if (wait > 0)
                await Task.Delay((int)wait, cancel);

            var response = await send();
            var limit = Limit.Read(response.Headers);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                bucket.FreeAt = Environment.TickCount64 + limit.NextSlotMs;
                return Translate(method, path, response, headerOnly);
            }

            Log.Warning("Fluxer rate limit: {Method} {Route}", method, RouteOf(path));
            var pause = Environment.TickCount64 + RetryAfterMs(response, limit);
            if (limit.IsGlobal)
                Volatile.Write(ref _globalFreeAt, (long)pause);
            else
                bucket.FreeAt = pause;

            if (!canResend)
                throw LimitReached();
        }
    }

    // A member waits for the answer of a command, so it gets the short queue, except for a ban.
    private static Queue QueueOf(string method, string path, bool isCommand)
    {
        if (method == "PUT" && BanRegex().IsMatch(path))
            return _banQueue;

        if (isCommand)
            return _queue;

        if (method == "DELETE" && MessageRegex().IsMatch(path))
            return _deleteQueue;

        return method is "PUT" or "DELETE" && MemberRoleRegex().IsMatch(path) ? _roleQueue : _queue;
    }

    private Bucket EnterBucket(string key, bool isCommand, int places)
    {
        while (true)
        {
            var bucket = _buckets.GetOrAdd(key, static _ => new());
            switch (bucket.TryEnter(isCommand, places))
            {
                case true:
                    return bucket;
                case false:
                    throw LimitReached();
                default:
                    _buckets.TryRemove(new KeyValuePair<string, Bucket>(key, bucket));
                    break;
            }
        }
    }

    private void RemoveIdleBuckets()
    {
        var now = Environment.TickCount64;
        var cleanupAt = Volatile.Read(ref _nextCleanupAt);
        if (now < cleanupAt || Interlocked.CompareExchange(ref _nextCleanupAt, now + CLEANUP_INTERVAL_MS, cleanupAt) != cleanupAt)
            return;

        foreach (var entry in _buckets)
        {
            if (entry.Value.TryRetire(now))
                _buckets.TryRemove(entry);
        }
    }

    private RestResponse Translate(string method, string path, RestResponse response, bool headerOnly)
    {
        // The limits are handled here, so Discord.Net must not count them a second time.
        var headers = response.Headers
            .Where(static x => !x.Key.StartsWith("X-RateLimit", StringComparison.OrdinalIgnoreCase)
                               && !x.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);

        var failed = (int)response.StatusCode >= 400;
        if (response.Stream is null || (headerOnly && !failed))
            return new(response.StatusCode, headers, response.Stream);

        JsonNode? node = null;
        try
        {
            if (response.Stream.Length > 0)
                node = JsonNode.Parse(response.Stream);
        }
        catch (JsonException)
        {
            // The text of the exception can hold a part of the answer.
            Log.Warning("Fluxer sent an answer which is not JSON: {Method} {Route} {Status}", method, RouteOf(path), (int)response.StatusCode);
        }

        if (failed)
        {
            var (status, error) = FluxerErrors.ToDiscord(response.StatusCode, node);
            if (error["code"]?.GetValue<int>() == (int)DiscordErrorCode.Requires2FA)
                FluxerCommand.Current?.RefuseWithoutTwoFactor();

            return new(status, headers, Body(error));
        }

        if (node is null)
            return new(response.StatusCode, headers, new MemoryStream());

        json.ToBot(node);
        return new(response.StatusCode, headers, Body(node));
    }

    private static bool IsUnknownMessage(RestResponse response)
    {
        var body = JsonNode.Parse(response.Stream);
        response.Stream.Position = 0;
        return body?["code"]?.GetValue<int>() == (int)DiscordErrorCode.UnknownMessage;
    }

    private static double RetryAfterMs(RestResponse response, Limit limit)
    {
        try
        {
            if (response.Stream is { Length: > 0 }
                && JsonNode.Parse(response.Stream)?["retry_after"] is JsonValue value
                && value.TryGetValue(out double seconds))
                return Math.Clamp(seconds, 0.05, 3600) * 1000;
        }
        catch (JsonException)
        {
            // A proxy can answer without JSON. The headers have the time too.
        }

        return Math.Clamp(limit.RetryAfterSeconds ?? 1, 0.05, 3600) * 1000;
    }

    // An answer with status 429 would not work: Discord.Net sends such a request again at once, without an end.
    private static HttpException LimitReached()
        => new(HttpStatusCode.TooManyRequests, null, null, "The Fluxer rate limit is reached");

    private static MemoryStream Body(JsonNode node)
        => new(Encoding.UTF8.GetBytes(FluxerJson.Write(node)));

    private static string BucketKey(string method, string path)
    {
        var major = IdRegex().Match(path);
        return $"{method} {RouteOf(path)} {(major.Success ? major.Value : string.Empty)}";
    }

    private static string RouteOf(string path)
    {
        var query = path.IndexOf('?', StringComparison.Ordinal);
        var route = query < 0 ? path : path[..query];

        // The path of a webhook, an interaction, an invite and a reaction holds a token, a code or an emoji.
        route = SecretPartRegex().Replace(route, "$1/{x}");
        return IdRegex().Replace(route, "{id}");
    }

    [GeneratedRegex(@"[0-9]{17,19}", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"((?:webhooks|interactions)/[0-9]+|invites|reactions)/[^/]+", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPartRegex();

    [GeneratedRegex(@"^guilds/[0-9]+/roles$", RegexOptions.CultureInvariant)]
    private static partial Regex NewRoleRegex();

    [GeneratedRegex(@"<@!?([0-9]+)>", RegexOptions.CultureInvariant)]
    private static partial Regex UserMentionRegex();

    [GeneratedRegex(@"<@&([0-9]+)>", RegexOptions.CultureInvariant)]
    private static partial Regex RoleMentionRegex();

    private sealed record Queue(int Places, TimeSpan MaxWait);

    public sealed class Bucket
    {
        private readonly Lock _lock = new();
        private int _commands;
        private int _background;
        private bool _isRetired;

        public readonly SemaphoreSlim Turn = new(1, 1);

        /// <summary>The background work waits here first, so a command waits for at most one request of it.</summary>
        public readonly SemaphoreSlim BackgroundTurn = new(1, 1);

        public double FreeAt;

        /// <summary>False when all places are taken, and null when the bucket is not in use any more.</summary>
        public bool? TryEnter(bool isCommand, int places)
        {
            lock (_lock)
            {
                if (_isRetired)
                    return null;

                ref var waiting = ref isCommand ? ref _commands : ref _background;
                if (waiting >= places)
                    return false;

                waiting++;
                return true;
            }
        }

        public void Leave(bool isCommand)
        {
            lock (_lock)
            {
                if (isCommand)
                    _commands--;
                else
                    _background--;
            }
        }

        /// <summary>A bucket without a request and without a pause holds nothing that a new one does not have.</summary>
        public bool TryRetire(long now)
        {
            lock (_lock)
                return _isRetired = _isRetired || (_commands == 0 && _background == 0 && FreeAt <= now);
        }
    }

    /// <summary>Fluxer gives back one request at a time. Its reset time is the time until all requests are back.</summary>
    public readonly record struct Limit(double NextSlotMs, bool IsGlobal, double? RetryAfterSeconds)
    {
        public static Limit Read(IReadOnlyDictionary<string, string> headers)
        {
            var total = Number(headers, "X-RateLimit-Limit");
            var left = Number(headers, "X-RateLimit-Remaining");
            var untilFull = Number(headers, "X-RateLimit-Reset-After");
            var next = left is <= 0 && total is > 0 && untilFull is { } seconds ? seconds * 1000 / total.Value : 0;
            var isGlobal = headers.TryGetValue("X-RateLimit-Global", out var global)
                           && global.Equals("true", StringComparison.OrdinalIgnoreCase);

            return new(next, isGlobal, Number(headers, "Retry-After"));
        }

        private static double? Number(IReadOnlyDictionary<string, string> headers, string name)
            => headers.TryGetValue(name, out var text)
               && double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
    }
}
