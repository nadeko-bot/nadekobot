#nullable disable
using System.Collections.Frozen;
using System.Net;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Db.Models;

namespace NadekoBot.Modules.Permissions.Services;

public sealed class FilterService : IExecOnMessage, IReadyExecutor
{
    public ConcurrentHashSet<ulong> InviteFilteringChannels { get; } = [];
    public ConcurrentHashSet<ulong> InviteFilteringServers { get; } = [];

    //serverid, filteredwords
    private readonly ConcurrentDictionary<ulong, FilteredWordSet> _serverFilteredWords = new();

    public ConcurrentHashSet<ulong> WordFilteringChannels { get; } = [];
    public ConcurrentHashSet<ulong> WordFilteringServers { get; } = [];

    public ConcurrentHashSet<ulong> LinkFilteringChannels { get; } = [];
    public ConcurrentHashSet<ulong> LinkFilteringServers { get; } = [];

    public const int MAX_ALLOWED_DOMAINS = 50;

    private readonly ConcurrentDictionary<ulong, AllowedDomainSet> _allowedDomains = new();
    private long _allowedDomainsVersion;

    public int Priority
        => int.MaxValue - 2;

    private const int MAX_PAUSED_CHANNELS = 1_000;
    private static readonly TimeSpan _deletePause = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _deleteTimeout = TimeSpan.FromSeconds(30);

    // channel id, the end of the pause after a 403 which the cached permissions did not predict
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _deletePausedUntil = new();

    private readonly DbService _db;
    private readonly ShardData _shardData;
    private readonly TimeProvider _time;

    public FilterService(DiscordSocketClient client, DbService db, ShardData shardData, TimeProvider timeProvider = null)
    {
        _db = db;
        _shardData = shardData;
        _time = timeProvider ?? TimeProvider.System;

        client.MessageUpdated += (oldData, newMsg, channel) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var guild = (channel as ITextChannel)?.Guild;

                    if (guild is null || newMsg is not IUserMessage usrMsg)
                        return;

                    await ExecOnMessageAsync(guild, usrMsg);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "The filter failed on an edited message in {ChannelId}", channel.Id);
                }
            });
            return Task.CompletedTask;
        };
    }

    public async Task OnReadyAsync()
    {
        await using var uow = _db.GetDbContext();

        var confs = await uow.GetTable<GuildFilterConfig>()
            .Where(Queries.GuildOnShard<GuildFilterConfig>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
            .LoadWith(x => x.FilterInvitesChannelIds)
            .LoadWith(x => x.FilterWordsChannelIds)
            .LoadWith(x => x.FilterLinksChannelIds)
            .LoadWith(x => x.FilteredWords)
            .ToListAsyncLinqToDB();

        foreach (var conf in confs)
        {
            foreach (var c in conf.FilterInvitesChannelIds)
                InviteFilteringChannels.Add(c.ChannelId);

            foreach (var c in conf.FilterWordsChannelIds)
                WordFilteringChannels.Add(c.ChannelId);

            foreach (var c in conf.FilterLinksChannelIds)
                LinkFilteringChannels.Add(c.ChannelId);

            if (conf.FilterInvites)
                InviteFilteringServers.Add(conf.GuildId);

            if (conf.FilterWords)
                WordFilteringServers.Add(conf.GuildId);

            if (conf.FilterLinks)
                LinkFilteringServers.Add(conf.GuildId);

            if (conf.FilteredWords.Count > 0)
            {
                var fws = _serverFilteredWords.GetOrAdd(conf.GuildId, static _ => new());
                fws.Load(conf.FilteredWords.Select(static x => x.Word));
            }
        }

        var version = Interlocked.Increment(ref _allowedDomainsVersion);
        var domains = await uow.GetTable<AllowedLinkDomain>()
            .Where(Queries.GuildOnShard<AllowedLinkDomain>(x => x.GuildId, _shardData.TotalShards, _shardData.ShardId))
            .Select(x => new { x.GuildId, x.Domain })
            .ToListAsyncLinqToDB();

        foreach (var group in domains.GroupBy(static x => x.GuildId))
        {
            StoreAllowedDomainsInternal(group.Key,
                new(version, group.Select(static x => x.Domain).ToFrozenSet(StringComparer.OrdinalIgnoreCase)));
        }
    }

    public async Task ClearFilteredWords(ulong guildId)
    {
        await using var uow = _db.GetDbContext();
        var fc = uow.FilterConfigForId(guildId,
            set => set.Include(x => x.FilteredWords)
                .Include(x => x.FilterWordsChannelIds));

        WordFilteringServers.TryRemove(guildId);
        _serverFilteredWords.TryRemove(guildId, out _);

        foreach (var c in fc.FilterWordsChannelIds)
            WordFilteringChannels.TryRemove(c.ChannelId);

        fc.FilterWords = false;
        fc.FilteredWords.Clear();
        fc.FilterWordsChannelIds.Clear();

        await uow.SaveChangesAsync();
    }

    public FilteredWords GetFilteredWords(ulong guildId)
        => _serverFilteredWords.TryGetValue(guildId, out var fws) ? fws.Snapshot : FilteredWords.Empty;

#nullable enable
    public async ValueTask<bool> ExecOnMessageAsync(IGuild? guild, IUserMessage msg)
#nullable disable
    {
        if (guild is null || msg.Author is not IGuildUser gu)
            return false;

        // Most servers have no filter, and the permissions of a member come from all of their roles.
        if (!HasAnyFilter(guild.Id, msg.Channel.Id) || gu.GuildPermissions.Administrator)
            return false;

        var invites = FilterInvites(guild, msg);
        var words = FilterWords(guild, msg, gu);
        var links = FilterLinks(guild, msg);

        if (invites || words || links)
        {
            await DeleteFilteredAsync(guild, msg);
            return true;
        }

        return false;
    }

    // A 403 counts toward Discord's limit of invalid requests, so the bot reads its cached permissions first.
    private async Task DeleteFilteredAsync(IGuild guild, IUserMessage msg)
    {
        var now = _time.GetUtcNow();
        var skip = GetDeleteBlock(await guild.GetCurrentUserAsync(), msg.Channel, now);
        if (skip is null && _deletePausedUntil.TryGetValue(msg.Channel.Id, out var pausedUntil))
        {
            if (pausedUntil > now)
                skip = "an earlier delete got 403";
            else
                _deletePausedUntil.TryRemove(msg.Channel.Id, out _);
        }

        if (skip is not null)
        {
            Log.Information("The filter did not delete a message in {GuildId} {ChannelId}: {Reason}",
                guild.Id,
                msg.Channel.Id,
                skip);
            return;
        }

        // A full rate-limit bucket waits past the request timeout, and only the token stops the wait.
        using var cts = new CancellationTokenSource(_deleteTimeout, _time);
        try
        {
            await msg.DeleteAsync(new RequestOptions { CancelToken = cts.Token });
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            // someone else already deleted the message
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            PauseDeletes(msg.Channel.Id, now);
            Log.Warning("The filter got 403 ({DiscordCode}) for a delete in {GuildId} {ChannelId} and stops deleting there for {Minutes} minutes",
                ex.DiscordCode,
                guild.Id,
                msg.Channel.Id,
                _deletePause.TotalMinutes);
        }
        catch (HttpException ex)
        {
            Log.Warning(ex, "The filter could not delete a message in {GuildId} {ChannelId}", guild.Id, msg.Channel.Id);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Log.Warning("The filter delete in {GuildId} {ChannelId} timed out", guild.Id, msg.Channel.Id);
        }
    }

    // The reason why the bot cannot delete messages in the channel, or null when it can.
    private static string GetDeleteBlock(IGuildUser bot, IMessageChannel channel, DateTimeOffset now)
    {
        if (bot is null)
            return "the cache has no member for the bot";

        if (channel is not IGuildChannel guildChannel || !PermissionsIn(bot, guildChannel).ManageMessages)
            return "the bot lacks Manage Messages";

        // Discord answers each delete of a bot with a timeout with 403.
        if (bot.TimedOutUntil is { } until && until > now)
            return "the bot has a timeout";

        return null;
    }

    // A 403 which the cached permissions did not predict is rare, so the map stays small; the cap keeps it bounded.
    private void PauseDeletes(ulong channelId, DateTimeOffset now)
    {
        if (_deletePausedUntil.Count >= MAX_PAUSED_CHANNELS)
        {
            foreach (var (id, until) in _deletePausedUntil)
            {
                if (until <= now)
                    _deletePausedUntil.TryRemove(id, out _);
            }
        }

        if (_deletePausedUntil.Count < MAX_PAUSED_CHANNELS)
            _deletePausedUntil[channelId] = now + _deletePause;
    }

    // A thread reads its overwrites from its parent channel, so a thread whose parent is not in the cache allows nothing.
    public static ChannelPermissions PermissionsIn(IGuildUser user, IGuildChannel channel)
        => channel is SocketThreadChannel { ParentChannel: null }
            ? ChannelPermissions.None
            : user.GetPermissions(channel);

    // The channels where a filter is on and the bot cannot delete messages, sorted by their position.
    public static IReadOnlyList<ulong> FindChannelsWithoutDelete(SocketGuild guild, ServerFilterSettings settings)
    {
        var bot = guild.CurrentUser;
        if (bot is null)
            return [];

        var found = new List<SocketGuildChannel>();
        var seen = new HashSet<ulong>();

        // A server-wide filter acts only where the bot can read the messages.
        if (settings.FilterInvitesEnabled || settings.FilterLinksEnabled || settings.FilterWordsEnabled)
        {
            foreach (var ch in guild.TextChannels)
            {
                if (ch is not SocketThreadChannel
                    && PermissionsIn(bot, ch) is { ViewChannel: true, ManageMessages: false }
                    && seen.Add(ch.Id))
                    found.Add(ch);
            }
        }

        foreach (var id in settings.FilterInvitesChannels
                     .Concat(settings.FilterLinksChannels)
                     .Concat(settings.FilterWordsChannels))
        {
            if (guild.GetChannel(id) is not { } ch || seen.Contains(id))
                continue;

            var perms = PermissionsIn(bot, ch);
            if ((!perms.ViewChannel || !perms.ManageMessages) && seen.Add(id))
                found.Add(ch);
        }

        return found.OrderBy(static x => x.Position).Select(static x => x.Id).ToList();
    }

    private bool HasAnyFilter(ulong guildId, ulong channelId)
        => InviteFilteringServers.Contains(guildId)
           || WordFilteringServers.Contains(guildId)
           || LinkFilteringServers.Contains(guildId)
           || InviteFilteringChannels.Contains(channelId)
           || WordFilteringChannels.Contains(channelId)
           || LinkFilteringChannels.Contains(channelId);

    private bool FilterWords(IGuild guild, IUserMessage usrMsg, IGuildUser gu)
    {
        if (!WordFilteringServers.Contains(guild.Id) && !WordFilteringChannels.Contains(usrMsg.Channel.Id))
            return false;

        if (!_serverFilteredWords.TryGetValue(guild.Id, out var fws))
            return false;

        var words = fws.Snapshot;
        if (words.IsEmpty)
            return false;

        if (usrMsg.Channel is ITextChannel ch && PermissionsIn(gu, ch).ManageMessages)
            return false;

        if (words.Matches(usrMsg.Content) || ForwardedHasFilteredWord(usrMsg.ForwardedMessages, words))
        {
            Log.Information("User {UserName} [{UserId}] used a filtered word in {ChannelId} channel",
                usrMsg.Author.ToString(),
                usrMsg.Author.Id,
                usrMsg.Channel.Id);

            return true;
        }

        return false;
    }

    private static bool ForwardedHasFilteredWord(IReadOnlyCollection<MessageSnapshot> forwards, FilteredWords words)
    {
        foreach (var f in forwards)
        {
            if (f.Message?.Content is { } content && words.Matches(content))
                return true;
        }

        return false;
    }

    private bool FilterInvites(IGuild guild, IUserMessage usrMsg)
    {
        if (guild is null)
            return false;
        if (usrMsg is null)
            return false;

        if (!InviteFilteringChannels.Contains(usrMsg.Channel.Id) && !InviteFilteringServers.Contains(guild.Id))
            return false;

        if (usrMsg.Channel is ITextChannel ch && usrMsg.Author is IGuildUser gu && PermissionsIn(gu, ch).ManageMessages)
            return false;

        if (FluxerLinks.HasInvite(usrMsg.Content, guild.Id) || ForwardedHasInvite(usrMsg.ForwardedMessages, guild.Id))
        {
            Log.Information("User {UserName} [{UserId}] sent a filtered invite to {ChannelId} channel",
                usrMsg.Author.ToString(),
                usrMsg.Author.Id,
                usrMsg.Channel.Id);

            return true;
        }

        return false;
    }

    private bool FilterLinks(IGuild guild, IUserMessage usrMsg)
    {
        if (guild is null)
            return false;
        if (usrMsg is null)
            return false;

        if (!LinkFilteringChannels.Contains(usrMsg.Channel.Id) && !LinkFilteringServers.Contains(guild.Id))
            return false;

        if (usrMsg.Channel is ITextChannel ch && usrMsg.Author is IGuildUser gu && PermissionsIn(gu, ch).ManageMessages)
            return false;

        var allowed = _allowedDomains.TryGetValue(guild.Id, out var set) ? set.Domains : null;
        if (LinkHosts.HasBlockedLink(usrMsg.Content, allowed) || ForwardedHasBlockedLink(usrMsg.ForwardedMessages, allowed))
        {
            Log.Information("User {UserName} [{UserId}] sent a filtered link to {ChannelId} channel",
                usrMsg.Author.ToString(),
                usrMsg.Author.Id,
                usrMsg.Channel.Id);

            return true;
        }

        return false;
    }

    private static bool ForwardedHasInvite(IReadOnlyCollection<MessageSnapshot> forwards, ulong guildId)
    {
        foreach (var f in forwards)
            if (f.Message?.Content is { } content && FluxerLinks.HasInvite(content, guildId))
                return true;
        return false;
    }

    private static bool ForwardedHasBlockedLink(IReadOnlyCollection<MessageSnapshot> forwards, FrozenSet<string> allowed)
    {
        foreach (var f in forwards)
        {
            if (f.Message?.Content is { } content && LinkHosts.HasBlockedLink(content, allowed))
                return true;
        }

        return false;
    }

    // Adds the domain, or removes it when the server already allows it.
    public async Task<LinkAllowResult> ToggleAllowedLinkDomainAsync(ulong guildId, string domain)
    {
        var result = await ToggleAllowedLinkDomainAsync(_db, guildId, domain);
        if (result != LinkAllowResult.LimitReached)
            await ReloadAllowedDomainsInternalAsync(guildId);

        return result;
    }

    public static async Task<LinkAllowResult> ToggleAllowedLinkDomainAsync(DbService db, ulong guildId, string domain)
    {
        await using var uow = db.GetDbContext();
        var removed = await uow.GetTable<AllowedLinkDomain>()
            .Where(x => x.GuildId == guildId && x.Domain == domain)
            .DeleteAsync();

        if (removed > 0)
            return LinkAllowResult.Removed;

        // The count and the insert are one statement, so parallel commands cannot pass the cap.
        await using var lctx = uow.CreateLinqToDBContext();
        var domains = lctx.GetTable<AllowedLinkDomain>();
        try
        {
            var inserted = await lctx.SelectQuery(() => 1)
                .Where(_ => domains.Count(d => d.GuildId == guildId) < MAX_ALLOWED_DOMAINS)
                .InsertAsync(domains,
                    _ => new AllowedLinkDomain
                    {
                        GuildId = guildId,
                        Domain = domain,
                    });

            return inserted > 0 ? LinkAllowResult.Added : LinkAllowResult.LimitReached;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
            when (ex.SqliteExtendedErrorCode == NadekoBot.Db.DbExtensions.SQLITE_CONSTRAINT_UNIQUE)
        {
            // another command added the same domain a moment ago
            return LinkAllowResult.Added;
        }
    }

    public async Task<IReadOnlyList<string>> GetAllowedLinkDomainsAsync(ulong guildId)
    {
        await using var uow = _db.GetDbContext();
        return await uow.GetTable<AllowedLinkDomain>()
            .Where(x => x.GuildId == guildId)
            .OrderBy(x => x.Domain)
            .Select(x => x.Domain)
            .ToListAsyncLinqToDB();
    }

    public async Task ClearAllowedLinkDomainsAsync(ulong guildId)
    {
        await using (var uow = _db.GetDbContext())
        {
            await uow.GetTable<AllowedLinkDomain>()
                .Where(x => x.GuildId == guildId)
                .DeleteAsync();
        }

        await ReloadAllowedDomainsInternalAsync(guildId);
    }

    // A load which starts later sees every write before it, so only a newer load may replace the set.
    private async Task ReloadAllowedDomainsInternalAsync(ulong guildId)
    {
        var version = Interlocked.Increment(ref _allowedDomainsVersion);

        await using var uow = _db.GetDbContext();
        var domains = await uow.GetTable<AllowedLinkDomain>()
            .Where(x => x.GuildId == guildId)
            .Select(x => x.Domain)
            .ToListAsyncLinqToDB();

        StoreAllowedDomainsInternal(guildId, new(version, domains.ToFrozenSet(StringComparer.OrdinalIgnoreCase)));
    }

    private void StoreAllowedDomainsInternal(ulong guildId, AllowedDomainSet next)
        => _allowedDomains.AddOrUpdate(guildId, next, (_, old) => old.Version > next.Version ? old : next);

    private sealed record AllowedDomainSet(long Version, FrozenSet<string> Domains);

    public async Task<ServerFilterSettings> GetFilterSettings(ulong guildId)
    {
        await using var uow = _db.GetDbContext();

        var conf = await uow.GetTable<GuildFilterConfig>()
            .Where(fi => fi.GuildId == guildId)
            .LoadWith(x => x.FilterInvitesChannelIds)
            .LoadWith(x => x.FilterLinksChannelIds)
            .LoadWith(x => x.FilterWordsChannelIds)
            .FirstOrDefaultAsyncLinqToDB();

        return new()
        {
            FilterInvitesChannels = conf?.FilterInvitesChannelIds.Select(x => x.ChannelId).ToArray() ?? [],
            FilterLinksChannels = conf?.FilterLinksChannelIds.Select(x => x.ChannelId).ToArray() ?? [],
            FilterWordsChannels = conf?.FilterWordsChannelIds.Select(x => x.ChannelId).ToArray() ?? [],
            FilterInvitesEnabled = conf?.FilterInvites ?? InviteFilteringServers.Contains(guildId),
            FilterLinksEnabled = conf?.FilterLinks ?? LinkFilteringServers.Contains(guildId),
            FilterWordsEnabled = conf?.FilterWords ?? WordFilteringServers.Contains(guildId),
            FilteredWordCount = GetFilteredWords(guildId).All.Count,
        };
    }

    public async Task<bool> ToggleServerLinkFilteringAsync(ulong guildId)
    {
        await using var uow = _db.GetDbContext();

        var fc = uow.FilterConfigForId(guildId);
        if (LinkFilteringServers.Add(guildId))
        {
            fc.FilterLinks = true;
        }
        else
        {
            LinkFilteringServers.TryRemove(guildId);
            fc.FilterLinks = false;
        }

        await uow.SaveChangesAsync();
        return fc.FilterLinks;
    }

    public async Task<bool> ToggleChannelLinkFilteringAsync(ulong guildId, ulong channelId)
    {
        await using var uow = _db.GetDbContext();

        var fc = uow.FilterConfigForId(guildId, set => set.Include(x => x.FilterLinksChannelIds));

        if (LinkFilteringChannels.Add(channelId))
        {
            fc.FilterLinksChannelIds.Add(new FilterLinksChannelId
            {
                ChannelId = channelId
            });

            await uow.SaveChangesAsync();
            return true;
        }

        LinkFilteringChannels.TryRemove(channelId);
        fc.FilterLinksChannelIds.RemoveWhere(x => x.ChannelId == channelId);
        await uow.SaveChangesAsync();
        return false;
    }

    public async Task<bool> ToggleServerInviteFilteringAsync(ulong guildId)
    {
        await using var uow = _db.GetDbContext();
        var fc = uow.FilterConfigForId(guildId);

        if (InviteFilteringServers.Add(guildId))
        {
            fc.FilterInvites = true;
            await uow.SaveChangesAsync();
            return true;
        }

        InviteFilteringServers.TryRemove(guildId);
        fc.FilterInvites = false;
        await uow.SaveChangesAsync();
        return false;
    }

    public async Task<bool> ToggleChannelInviteFilteringAsync(ulong guildId, ulong channelId)
    {
        await using var uow = _db.GetDbContext();
        var fc = uow.FilterConfigForId(guildId, set => set.Include(x => x.FilterInvitesChannelIds));

        if (InviteFilteringChannels.Add(channelId))
        {
            fc.FilterInvitesChannelIds.Add(new FilterChannelId()
            {
                ChannelId = channelId
            });

            await uow.SaveChangesAsync();
            return true;
        }

        InviteFilteringChannels.TryRemove(channelId);
        fc.FilterInvitesChannelIds.RemoveWhere(x => x.ChannelId == channelId);
        await uow.SaveChangesAsync();
        return false;
    }

    public async Task<bool> ToggleServerWordFilteringAsync(ulong guildId)
    {
        await using var uow = _db.GetDbContext();
        var fc = uow.FilterConfigForId(guildId);

        if (WordFilteringServers.Add(guildId))
        {
            fc.FilterWords = true;
            await uow.SaveChangesAsync();
            return true;
        }

        WordFilteringServers.TryRemove(guildId);
        fc.FilterWords = false;
        await uow.SaveChangesAsync();
        return false;
    }

    public async Task<bool> ToggleChannelWordFilteringAsync(ulong guildId, ulong channelId)
    {
        await using var uow = _db.GetDbContext();
        var fc = uow.FilterConfigForId(guildId, set => set.Include(x => x.FilterWordsChannelIds));

        if (WordFilteringChannels.Add(channelId))
        {
            fc.FilterWordsChannelIds.Add(new FilterWordsChannelId()
            {
                ChannelId = channelId
            });

            await uow.SaveChangesAsync();
            return true;
        }

        WordFilteringChannels.TryRemove(channelId);
        fc.FilterWordsChannelIds.RemoveWhere(x => x.ChannelId == channelId);
        await uow.SaveChangesAsync();
        return false;
    }

    public async Task<FilterWordResult> ToggleFilteredWordAsync(ulong guildId, string word)
    {
        word = word.Trim();

        var sfw = _serverFilteredWords.GetOrAdd(guildId, static _ => new());

        // the database waits up to 30 s for a busy write lock
        if (!await sfw.WriteLock.WaitAsync(TimeSpan.FromSeconds(35)))
            throw new TimeoutException("Another filtered word change of this server did not end.");

        try
        {
            await using var uow = _db.GetDbContext();
            var fc = uow.FilterConfigForId(guildId, set => set.Include(x => x.FilteredWords));

            // a command can come before OnReadyAsync loaded the words of this server
            sfw.Load(fc.FilteredWords.Select(static x => x.Word));

            var result = sfw.Toggle(word);
            if (result == FilterWordResult.Added)
            {
                fc.FilteredWords.Add(new FilteredWord()
                {
                    Word = word
                });
            }
            else if (result == FilterWordResult.Removed)
            {
                fc.FilteredWords.RemoveWhere(x => string.Equals(x.Word,
                    word,
                    StringComparison.InvariantCultureIgnoreCase));
            }
            else
            {
                return result;
            }

            try
            {
                await uow.SaveChangesAsync();
            }
            catch
            {
                sfw.Revert(word, result);
                throw;
            }

            return result;
        }
        finally
        {
            sfw.WriteLock.Release();
        }
    }
}
