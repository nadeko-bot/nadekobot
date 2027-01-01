using NadekoBot.Modules.Utility.Services;
using Newtonsoft.Json;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NadekoBot.Modules.Administration;
using NadekoBot.Modules.Searches.Common;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;
using Image = SixLabors.ImageSharp.Image;

namespace NadekoBot.Modules.Utility;

public partial class Utility : NadekoModule
{
    public enum CreateInviteType
    {
        Any,
        New
    }

    public enum MeOrBot
    {
        Me,
        Bot
    }

    private static readonly JsonSerializerOptions _showEmbedSerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = LowerCaseNamingPolicy.Default
    };

    private const int MAX_EMOJI_BYTES = 256 * 1024;
    private const long MAX_EMOJI_PIXELS = 1024L * 1024;

    public const int MAX_SAY_FILES = 4;
    public const int MAX_SAY_FILES_MB = 10;
    private const int MAX_SAY_FILES_BYTES = MAX_SAY_FILES_MB * 1024 * 1024;

    // IS_SPOILER in the Discord API docs; Discord.Net 3.19.0 has no name for this flag
    private const AttachmentFlags SPOILER_FLAG = (AttachmentFlags)(1 << 3);

    private static readonly TimeSpan _sayFilesCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _saySlotTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _sayDownloadTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _sayUploadTimeout = TimeSpan.FromSeconds(30);

    // longer than one send can take, so a server never holds two slots
    private static readonly TimeSpan _sayFilesHold =
        _saySlotTimeout + _sayDownloadTimeout + _sayUploadTimeout + _sayFilesCooldown;

    // the files stay in memory while they are sent, so the slots bound the memory of the process
    private static readonly SemaphoreSlim _sayFileSlots = new(2);

    private readonly DiscordSocketClient _client;
    private readonly ICoordinator _coord;
    private readonly IStatsService _stats;
    private readonly IBotCreds _creds;
    private readonly DownloadTracker _tracker;
    private readonly IHttpClientFactory _httpFactory;
    private readonly VerboseErrorsService _veService;
    private readonly AfkService _afkService;
    private readonly IBotCache _cache;

    public Utility(
        DiscordSocketClient client,
        ICoordinator coord,
        IStatsService stats,
        IBotCreds creds,
        DownloadTracker tracker,
        IHttpClientFactory httpFactory,
        VerboseErrorsService veService,
        AfkService afkService,
        IBotCache cache)
    {
        _client = client;
        _coord = coord;
        _stats = stats;
        _creds = creds;
        _tracker = tracker;
        _httpFactory = httpFactory;
        _veService = veService;
        _afkService = afkService;
        _cache = cache;
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    [Priority(1)]
    public Task Say(ITextChannel channel, [Leftover] SmartText message)
        => SayInternalAsync(channel, message);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    [Priority(0)]
    public async Task Say([Leftover] SmartText message)
    {
        // only a mention counts, because a one-word message can also be the name of a channel
        if (message is SmartPlainText { Text: var text }
            && GetOwnFiles(ctx.Message).Count > 0
            && MentionUtils.TryParseChannel(text.Trim(), out var channelId)
            && await ctx.Guild.GetTextChannelAsync(channelId, CacheMode.CacheOnly) is { } channel)
        {
            await SayInternalAsync(channel, null);
            return;
        }

        await SayInternalAsync((ITextChannel)ctx.Channel, message);
    }

    // The help and the command list read the first overload, so this one stays last.
    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    [HasOwnFiles]
    [Priority(0)]
    public Task Say()
        => SayInternalAsync((ITextChannel)ctx.Channel, null);

    // Without a file the overload does not match, so the member gets the usual error for a missing argument.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class HasOwnFilesAttribute : PreconditionAttribute
    {
        public override Task<PreconditionResult> CheckPermissionsAsync(
            ICommandContext context,
            CommandInfo command,
            IServiceProvider services)
            => Task.FromResult(GetOwnFiles(context.Message).Count > 0
                ? PreconditionResult.FromSuccess()
                : PreconditionResult.FromError("Attach a file to the message."));
    }

    private static IReadOnlyCollection<IAttachment> GetOwnFiles(IUserMessage message)
        => message is DoAsUserMessage { HasOwnFiles: false }
            ? []
            : message.Attachments;

    private async Task SayInternalAsync(ITextChannel channel, SmartText? message)
    {
        if (!((IGuildUser)ctx.User).GetPermissions(channel).SendMessages)
        {
            await Response().Error(strs.insuf_perms_u).SendAsync();
            return;
        }

        if (!((ctx.Guild as SocketGuild)?.CurrentUser.GetPermissions(channel).SendMessages ?? false))
        {
            await Response().Error(strs.insuf_perms_i).SendAsync();
            return;
        }

        var attachments = GetOwnFiles(ctx.Message);
        if (attachments.Count == 0)
        {
            await SendSayAsync(channel, message);
            return;
        }

        if (await SayWithFilesAsync(channel, message, attachments) is { } error)
            await Response().Error(error).SendAsync();
    }

    private async Task SendSayAsync(
        ITextChannel channel,
        SmartText? message,
        IReadOnlyCollection<FileAttachment>? files = null,
        RequestOptions? options = null)
    {
        var response = Response()
            .Channel(channel)
            .UserBasedMentions()
            .NoReply();

        if (message is not null)
            response.Text(await repSvc.ReplaceAsync(message, new ReplacementContext(Context)));

        if (files is not null)
            response.Files(files, options);

        await response.SendAsync();
    }

    // Returns the error to show, or null when the message was sent.
    private async Task<LocStr?> SayWithFilesAsync(
        ITextChannel channel,
        SmartText? message,
        IReadOnlyCollection<IAttachment> attachments)
    {
        if (!((IGuildUser)ctx.User).GetPermissions(channel).AttachFiles
            || !((ctx.Guild as SocketGuild)?.CurrentUser.GetPermissions(channel).AttachFiles ?? false))
            return strs.say_files_perms(channel.Mention);

        if (attachments.Count > MAX_SAY_FILES || attachments.Sum(static x => (long)x.Size) > MAX_SAY_FILES_BYTES)
            return strs.say_files_limit(MAX_SAY_FILES, MAX_SAY_FILES_MB);

        var memberKey = new TypedKey<bool>($"say:files:user:{ctx.User.Id}");
        if (!await _cache.AddAsync(memberKey, true, _sayFilesCooldown, overwrite: false))
            return strs.say_files_wait(_sayFilesCooldown.TotalSeconds);

        var serverKey = new TypedKey<bool>($"say:files:{ctx.Guild.Id}");
        if (!await _cache.AddAsync(serverKey, true, _sayFilesHold, overwrite: false))
        {
            // another member sends files now, which can take much longer than the cooldown
            await _cache.RemoveAsync(memberKey);
            return strs.say_files_busy;
        }

        try
        {
            return await SendSayFilesAsync(channel, message, attachments);
        }
        finally
        {
            await _cache.AddAsync(serverKey, true, _sayFilesCooldown);
        }
    }

    private async Task<LocStr?> SendSayFilesAsync(
        ITextChannel channel,
        SmartText? message,
        IReadOnlyCollection<IAttachment> attachments)
    {
        if (!await _sayFileSlots.WaitAsync(_saySlotTimeout))
            return strs.say_files_busy;

        var files = new List<FileAttachment>(attachments.Count);
        try
        {
            if (!await DownloadSayFilesAsync(attachments, files))
                return strs.say_files_download_failed;

            using var cts = new CancellationTokenSource(_sayUploadTimeout);
            await SendSayAsync(channel, message, files, new() { CancelToken = cts.Token });
            return null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not send a message with {Count} files to {ChannelId}", files.Count, channel.Id);
            return strs.say_files_send_failed;
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();

            _sayFileSlots.Release();
        }
    }

    private async Task<bool> DownloadSayFilesAsync(
        IReadOnlyCollection<IAttachment> attachments,
        List<FileAttachment> files)
    {
        using var cts = new CancellationTokenSource(_sayDownloadTimeout);
        using var http = _httpFactory.CreateClient(ExternalHttp.CLIENT_NAME);
        var bytesLeft = MAX_SAY_FILES_BYTES;
        try
        {
            foreach (var attachment in attachments)
            {
                if (await http.GetBytesLimitedAsync(attachment.Url, bytesLeft, cts.Token) is not { } bytes)
                    return false;

                bytesLeft -= bytes.Length;
                files.Add(new(new MemoryStream(bytes, false),
                    attachment.Filename,
                    attachment.Description,
                    isSpoiler: attachment.Flags.HasFlag(SPOILER_FLAG)));
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            Log.Warning(ex, "Could not download the files of message {MessageId}", ctx.Message.Id);
            return false;
        }
    }

    [Cmd]
    [DiscordOnly]
    [RequireContext(ContextType.Guild)]
    public async Task WhosPlaying([Leftover] string? game)
    {
        game = game?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(game))
            return;

        if (ctx.Guild is not SocketGuild socketGuild)
        {
            Log.Warning("Can't cast guild to socket guild");
            return;
        }

        var userNames = new List<IUser>(socketGuild.Users.Count / 100);
        foreach (var user in socketGuild.Users)
        {
            var activity = user.Activities.FirstOrDefault(x => x.Name is not null && x.Name.ToUpperInvariant() == game);
            if (activity is not null)
            {
                game = activity.Name;
                userNames.Add(user);
            }
        }

        await Response()
            .Sanitize()
            .Paginated()
            .Items(userNames)
            .PageSize(20)
            .Page((names, _) =>
            {
                var eb = CreateEmbed()
                    .WithTitle(GetText(strs.whos_playing_game(userNames.Count, game)));
                
                if (names.Count == 0)
                {
                    return CreateEmbed()
                        .WithErrorColor()
                        .WithDescription(GetText(strs.nobody_playing_game));
                }

                eb = eb.WithOkColor();

                var users = names.Join('\n');

                return eb.WithDescription(users);
            })
            .SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(0)]
    public async Task InRole(int page, params IRole[] roles)
    {
        if (--page < 0)
            return;

        await ctx.Channel.TriggerTypingAsync();
        var incomplete = !await _tracker.EnsureUsersDownloadedAsync(ctx.Guild);

        var users = await ctx.Guild.GetUsersAsync(
            CacheMode.CacheOnly
        );

        var roleIds = roles.Select(r => r.Id).ToHashSet();

        users = (roleIds.Count == 0
                ? users.Where(u => u.RoleIds.Count <= 1)
                : users.Where(u => roleIds.IsSubsetOf(u.RoleIds)))
            .OrderBy(x => x.DisplayName)
            .ToList();

        var roleUsers = new List<string>(users.Count);
        foreach (var u in users)
        {
            roleUsers.Add($"{u.Mention} `{u.Id}`");
        }

        var rolesText = roleIds.Count == 0
            ? "No Role"
            : string.Join(" ", roles.Select(r => Format.Bold(r.Name)));

        await Response()
            .Paginated()
            .Items(roleUsers)
            .PageSize(20)
            .CurrentPage(page)
            .Page((pageUsers, _) =>
            {
                var eb = CreateEmbed()
                    .WithOkColor()
                    .WithTitle($"{rolesText} ({roleUsers.Count})");

                if (incomplete)
                    eb.WithDescription(GetText(strs.members_incomplete));

                if (pageUsers.Count == 0)
                    eb.AddField(GetText(strs.inrole_users), GetText(strs.inrole_nobody));
                else
                    eb.AddField(GetText(strs.inrole_users), string.Join("\n", pageUsers));

                return eb;
            })
            .SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(1)]
    public Task InRole(params IRole[] roles)
        => InRole(1, roles);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(2)]
    public Task InRole(int page, [Leftover] IRole role)
        => InRole(page, new[] { role });

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [Priority(3)]
    public Task InRole([Leftover] IRole role)
        => InRole(1, new[] { role });

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task CheckPerms(MeOrBot who = MeOrBot.Me)
    {
        var user = who == MeOrBot.Me ? (IGuildUser)ctx.User : ((SocketGuild)ctx.Guild).CurrentUser;
        var perms = user.GetPermissions((ITextChannel)ctx.Channel);
        await SendPerms(perms);
    }

    private async Task SendPerms(ChannelPermissions perms)
    {
        var builder = new StringBuilder();
        foreach (var p in perms.GetType()
                     .GetProperties()
                     .Where(static p =>
                     {
                         var method = p.GetGetMethod();
                         if (method is null)
                             return false;
                         return !method.GetParameters().Any();
                     }))
            builder.AppendLine($"{p.Name} : {p.GetValue(perms, null)}");
        await Response().Confirm(builder.ToString()).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task UserId([Leftover] IGuildUser? target = null)
    {
        var usr = target ?? ctx.User;
        await Response()
            .Confirm(strs.userid("🆔",
                Format.Bold(usr.ToString()),
                Format.Code(usr.Id.ToString())))
            .SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task RoleId([Leftover] IRole role)
        => await Response()
            .Confirm(strs.roleid("🆔",
                Format.Bold(role.ToString()),
                Format.Code(role.Id.ToString())))
            .SendAsync();

    [Cmd]
    public async Task ChannelId()
        => await Response().Confirm(strs.channelid("🆔", Format.Code(ctx.Channel.Id.ToString()))).SendAsync();

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task ServerId()
        => await Response().Confirm(strs.serverid("🆔", Format.Code(ctx.Guild.Id.ToString()))).SendAsync();

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task Roles(IGuildUser? target, int page = 1)
    {
        var guild = ctx.Guild;

        const int rolesPerPage = 20;

        if (page is < 1 or > 100)
            return;

        if (target is not null)
        {
            var roles = target.GetRoles()
                .Except(new[] { guild.EveryoneRole })
                .OrderBy(r => -r.Position)
                .Skip((page - 1) * rolesPerPage)
                .Take(rolesPerPage)
                .ToArray();
            if (!roles.Any())
                await Response().Error(strs.no_roles_on_page).SendAsync();
            else
            {
                await Response()
                    .Confirm(GetText(strs.roles_page(page, Format.Bold(target.ToString()))),
                        "\n• " + string.Join("\n• ", (IEnumerable<IRole>)roles))
                    .SendAsync();
            }
        }
        else
        {
            var roles = guild.Roles.Except(new[] { guild.EveryoneRole })
                .OrderBy(r => -r.Position)
                .Skip((page - 1) * rolesPerPage)
                .Take(rolesPerPage)
                .ToArray();
            if (!roles.Any())
                await Response().Error(strs.no_roles_on_page).SendAsync();
            else
            {
                await Response()
                    .Confirm(GetText(strs.roles_all_page(page)),
                        "\n• " + string.Join("\n• ", (IEnumerable<IRole>)roles).SanitizeMentions(true))
                    .SendAsync();
            }
        }
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task Roles(int page = 1)
        => Roles(null, page);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task ChannelTopic([Leftover] ITextChannel? channel = null)
    {
        if (channel is null)
            channel = (ITextChannel)ctx.Channel;

        var topic = channel.Topic;
        if (string.IsNullOrWhiteSpace(topic))
            await Response().Error(strs.no_topic_set).SendAsync();
        else
            await Response().Confirm(GetText(strs.channel_topic), topic).SendAsync();
    }

    [Cmd]
    public async Task Stats()
    {
        var ownerIds = string.Join("\n", _creds.OwnerIds);
        if (string.IsNullOrWhiteSpace(ownerIds))
            ownerIds = "-";

        var eb = CreateEmbed()
            .WithOkColor()
            .WithAuthor($"NadekoBot v{StatsService.BotVersion}",
                _client.CurrentUser.GetDisplayAvatarUrl(),
                "https://nadeko.bot")
            .AddField(GetText(strs.author), _stats.Author, true)
            .AddField(GetText(strs.botid), _client.CurrentUser.Id.ToString(), true)
            .AddField(GetText(strs.shard),
                // Fluxer is one more shard after the ones of Discord.
                $"#{_client.ShardId} / {Math.Max(_client.ShardId + 1, _creds.TotalShards)}",
                true)
            .AddField(GetText(strs.commands_ran), _stats.CommandsRan.ToString(), true)
            .AddField(GetText(strs.messages),
                $"{_stats.MessageCounter} ({_stats.MessagesPerSecond:F2}/sec)",
                true)
            .AddField(GetText(strs.memory),
                FormattableString.Invariant($"{_stats.GetPrivateMemoryMegabytes():F2} MB"),
                true)
            .AddField(GetText(strs.owner_ids), ownerIds, true)
            .AddField(GetText(strs.uptime), _stats.GetUptimeString("\n"), true)
            .AddField(GetText(strs.presence),
                GetText(strs.presence_txt(await _coord.GetGuildCountAsync(),
                    _stats.TextChannels,
                    _stats.VoiceChannels)),
                true);

        await Response()
            .Embed(eb)
            .SendAsync();
    }

    [Cmd]
    public async Task Showemojis([Leftover] string _)
    {
        var tags = ctx.Message.Tags.Where(t => t.Type == TagType.Emoji).Select(t => (Emote)t.Value);

        var result = string.Join("\n", tags.Select(m => GetText(strs.showemojis(m, m.Url))));

        if (string.IsNullOrWhiteSpace(result))
            await Response().Error(strs.showemojis_none).SendAsync();
        else
            await Response().Text(result.TrimTo(2000)).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(2)]
    public Task EmojiAdd(string name, Emote emote)
        => EmojiAdd(name, FluxerLinks.GetFileUrl(emote.Url));

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(1)]
    public Task EmojiAdd(Emote emote)
        => EmojiAdd(emote.Name, FluxerLinks.GetFileUrl(emote.Url));

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(0)]
    public async Task EmojiAdd(string name, string? url = null)
    {
        name = name.Trim(':');

        url ??= ctx.Message.Attachments.FirstOrDefault()?.Url;

        if (url is null)
            return;

        if (!UrlExtensions.IsPublicUrl(url))
        {
            await Response().Error(strs.invalid_emoji_link).SendAsync();
            return;
        }

        byte[] imgBytes;
        bool isGif;
        using (var http = _httpFactory.CreateClient(ExternalHttp.CLIENT_NAME))
        using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            if (!res.IsSuccessStatusCode
                || !res.IsImage()
                || await ExternalHttp.ReadLimitedAsync(res.Content, MAX_EMOJI_BYTES) is not { } img)
            {
                await Response().Error(strs.invalid_emoji_link).SendAsync();
                return;
            }

            imgBytes = img.Buffer.AsSpan(0, img.Length).ToArray();
            ArrayPool<byte>.Shared.Return(img.Buffer);
        }

        try
        {
            isGif = Image.DetectFormat(imgBytes) is GifFormat;
        }
        catch (Exception)
        {
            await Response().Error(strs.invalid_emoji_link).SendAsync();
            return;
        }

        Emote em;
        try
        {
            em = await ctx.Guild.CreateEmoteAsync(name, new(new MemoryStream(imgBytes, false)));
        }
        catch (HttpException hex) when (hex.DiscordCode == DiscordErrorCode.MaximumEmojisReached && !isGif)
        {
            // Fluxer has the same slots for all emojis, so a GIF does not help there.
            if (!HasButtons)
            {
                await Response().Error(strs.emoji_add_error).SendAsync();
                return;
            }

            var inter = _inter.Create(ctx.User.Id,
                new ButtonBuilder("Retry as GIF",
                    "emojiadd:gif:" + ctx.Message.Id,
                    ButtonStyle.Primary),
                async (smc) =>
                {
                    await smc.DeferAsync();
                    try
                    {
                        var info = Image.Identify(imgBytes);
                        if ((long)info.Width * info.Height > MAX_EMOJI_PIXELS)
                        {
                            await Response().Error(strs.emoji_add_error).SendAsync();
                            return;
                        }

                        using var img = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, imgBytes);

                        img.Frames.AddFrame(img.Frames[0]);

                        foreach (var frame in img.Frames.OfType<ImageFrame<Rgba32>>())
                            frame.Metadata.GetGifMetadata().DisposalMethod = GifDisposalMethod.RestoreToBackground;

                        await using var gifStream = new MemoryStream();
                        await img.SaveAsGifAsync(gifStream);
                        gifStream.Position = 0;

                        var gifEm = await ctx.Guild.CreateEmoteAsync(name, new(gifStream));
                        await Response().Confirm(strs.emoji_added(gifEm.ToString())).SendAsync();
                    }
                    catch (Exception ex2)
                    {
                        Log.Warning(ex2, "Error adding emoji as gif on server {GuildId}", ctx.Guild.Id);
                        await Response().Error(strs.emoji_add_error).SendAsync();
                    }
                });

            await Response()
                .Error(strs.emoji_slots_full_retry_gif)
                .Interaction(inter)
                .SendAsync();
            return;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error adding emoji on server {GuildId}", ctx.Guild.Id);

            await Response().Error(strs.emoji_add_error).SendAsync();
            return;
        }

        await Response().Confirm(strs.emoji_added(em.ToString())).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(0)]
    public async Task EmojiRemove(params Emote[] emotes)
    {
        if (emotes.Length == 0)
            return;

        var g = (SocketGuild)ctx.Guild;

        var fails = new List<Emote>();
        foreach (var emote in emotes)
        {
            var guildEmote = g.Emotes.FirstOrDefault(x => x.Id == emote.Id);
            if (guildEmote is null)
            {
                fails.Add(emote);
            }
            else
            {
                await ctx.Guild.DeleteEmoteAsync(guildEmote);
            }
        }

        if (fails.Count > 0)
        {
            await Response().Pending(strs.emoji_not_removed(fails.Select(x => x.ToString()).Join(" "))).SendAsync();
            return;
        }

        await ctx.OkAsync();
    }

    private const int MAX_EMOJI_ROLES = 20;
    private const int MAX_EMOJI_ROLES_PER_COMMAND = 10;

    [Cmd]
    [DiscordOnly]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(0)]
    public async Task EmojiRoles()
    {
        var limited = ctx.Guild.Emotes
            .Where(x => x.RoleIds.Count > 0)
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (limited.Count == 0)
        {
            await Response().Pending(strs.emoji_roles_none).SendAsync();
            return;
        }

        await Response()
            .Paginated()
            .Items(limited)
            .PageSize(10)
            .Page((emotes, _) =>
            {
                var embed = CreateEmbed()
                    .WithOkColor()
                    .WithTitle(GetText(strs.emoji_roles_list_title));

                foreach (var emote in emotes)
                    embed.AddField($"{emote} {emote.Name}", FormatEmojiRoles(emote.RoleIds));

                return embed;
            })
            .SendAsync();
    }

    [Cmd]
    [DiscordOnly]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Priority(1)]
    public async Task EmojiRoles(Emote emote, params IRole[] roles)
    {
        if (roles.Length == 0)
        {
            if (await GetGuildEmoteAsync(emote) is { } shown)
                await SendEmojiRolesAsync(shown, shown.RoleIds);

            return;
        }

        if (roles.Length > MAX_EMOJI_ROLES_PER_COMMAND)
        {
            await Response().Error(strs.emoji_roles_too_many_args(MAX_EMOJI_ROLES_PER_COMMAND)).SendAsync();
            return;
        }

        if (roles.Any(r => r.Id == ctx.Guild.Id))
        {
            await Response().Error(strs.emoji_roles_no_everyone).SendAsync();
            return;
        }

        if (await GetGuildEmoteAsync(emote) is not { } guildEmote
            || !await CheckNotManagedAsync(guildEmote))
            return;

        var newIds = guildEmote.RoleIds.ToList();
        foreach (var roleId in roles.Select(r => r.Id).Distinct())
        {
            if (!newIds.Remove(roleId))
                newIds.Add(roleId);
        }

        if (newIds.Count > MAX_EMOJI_ROLES)
        {
            await Response().Error(strs.emoji_roles_too_many(MAX_EMOJI_ROLES)).SendAsync();
            return;
        }

        // only this path calls Discord; [Ratelimit] would also block the list overload, since overloads share its key
        if (await _cache.GetRatelimitAsync(new($"emojiroles:{ctx.User.Id}"), 5.Seconds()) is { } rem)
        {
            await Response().Error(strs.emoji_roles_cooldown(Math.Ceiling(rem.TotalSeconds))).SendAsync();
            return;
        }

        await ModifyEmojiRolesAsync(guildEmote, newIds);
    }

    [Cmd]
    [DiscordOnly]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    [Ratelimit(5)]
    public async Task EmojiRolesReset(Emote emote)
    {
        if (await GetGuildEmoteAsync(emote) is not { } guildEmote
            || !await CheckNotManagedAsync(guildEmote))
            return;

        await ModifyEmojiRolesAsync(guildEmote, []);
    }

    private async Task<GuildEmote?> GetGuildEmoteAsync(Emote emote)
    {
        var guildEmote = ctx.Guild.Emotes.FirstOrDefault(x => x.Id == emote.Id);
        if (guildEmote is null)
            await Response().Error(strs.emoji_roles_not_found).SendAsync();

        return guildEmote;
    }

    private async Task<bool> CheckNotManagedAsync(GuildEmote guildEmote)
    {
        if (!guildEmote.IsManaged)
            return true;

        await Response().Error(strs.emoji_roles_managed).SendAsync();
        return false;
    }

    private async Task ModifyEmojiRolesAsync(GuildEmote guildEmote, IReadOnlyList<ulong> roleIds)
    {
        // an id which is not in the cache belongs to a deleted role, so it is dropped
        var roles = roleIds
            .Select(ctx.Guild.GetRole)
            .Where(r => r is not null)
            .ToArray();

        GuildEmote updated;
        try
        {
            updated = await ctx.Guild.ModifyEmoteAsync(guildEmote,
                p => p.Roles = roles,
                new RequestOptions { RetryMode = RetryMode.Retry502 });
        }
        catch (Exception ex) when (ex is RateLimitedException or TimeoutException
                                       || ex is HttpException { HttpCode: HttpStatusCode.TooManyRequests })
        {
            await Response().Error(strs.emoji_roles_ratelimited).SendAsync();
            return;
        }
        catch (HttpException ex) when (ex.HttpCode is HttpStatusCode.Forbidden
                                       || ex.DiscordCode == DiscordErrorCode.MissingPermissions)
        {
            await Response().Error(strs.insuf_perms_i).SendAsync();
            return;
        }
        catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownEmoji)
        {
            await Response().Error(strs.emoji_roles_not_found).SendAsync();
            return;
        }

        await SendEmojiRolesAsync(updated, updated.RoleIds);
    }

    private async Task SendEmojiRolesAsync(GuildEmote emote, IReadOnlyCollection<ulong> roleIds)
    {
        if (roleIds.Count == 0)
        {
            await Response().Confirm(strs.emoji_roles_everyone(emote.ToString())).SendAsync();
            return;
        }

        var text = GetText(strs.emoji_roles(emote.ToString(), FormatEmojiRoles(roleIds)));

        var botRoleIds = ((SocketGuild)ctx.Guild).CurrentUser?.Roles.Select(r => r.Id).ToHashSet();
        if (botRoleIds is not null && !roleIds.Any(botRoleIds.Contains))
            text += "\n\n" + GetText(strs.emoji_roles_bot_warning);

        await Response().Confirm(text).SendAsync();
    }

    private static string FormatEmojiRoles(IEnumerable<ulong> roleIds)
        => roleIds.Select(id => $"<@&{id}>").Join(" ");


    [Cmd]
    [RequireContext(ContextType.Guild)]
    [BotPerm(GuildPerm.ManageEmojisAndStickers)]
    [UserPerm(GuildPerm.ManageEmojisAndStickers)]
    public async Task StickerAdd(string? name = null, string? description = null, params string[] tags)
    {
        string format;
        Stream? stream = null;

        try
        {
            if (ctx.Message.Stickers.Count is 1 && ctx.Message.Stickers.First() is SocketSticker ss)
            {
                name ??= ss.Name;
                description = ss.Description;
                tags = tags is null or { Length: 0 } ? ss.Tags.ToArray() : tags;
                format = FormatToExtension(ss.Format);

                using var http = _httpFactory.CreateClient();
                stream = await http.GetStreamAsync(FluxerLinks.GetFileUrl(ss.GetStickerUrl()));
            }
            else if (ctx.Message.Attachments.Count is 1 && name is not null)
            {
                if (tags.Length == 0)
                    tags = [name];

                if (ctx.Message.Attachments.Count != 1)
                {
                    await Response().Error(strs.sticker_error).SendAsync();
                    return;
                }

                var attach = ctx.Message.Attachments.First();


                if (attach.Size > 512_000 || attach.Width != 300 || attach.Height != 300)
                {
                    await Response().Error(strs.sticker_error).SendAsync();
                    return;
                }

                format = attach.Filename
                    .Split('.')
                    .Last()
                    .ToLowerInvariant();

                if (string.IsNullOrWhiteSpace(format) || (format != "png" && format != "apng"))
                {
                    await Response().Error(strs.sticker_error).SendAsync();
                    return;
                }

                using var http = _httpFactory.CreateClient();
                stream = await http.GetStreamAsync(attach.Url);
            }
            else
            {
                await Response().Error(strs.sticker_error).SendAsync();
                return;
            }

            try
            {
                await ctx.Guild.CreateStickerAsync(
                    name,
                    stream,
                    $"{name}.{format}",
                    tags,
                    string.IsNullOrWhiteSpace(description) ? "Missing description" : description
                );

                await ctx.OkAsync();
            }
            catch
                (Exception ex)
            {
                Log.Warning(ex, "Error occurred while adding a sticker: {Message}", ex.Message);
                await Response().Error(strs.error_occured).SendAsync();
            }
        }
        finally
        {
            await (stream?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
    }

    private static string FormatToExtension(StickerFormatType format)
    {
        switch (format)
        {
            case StickerFormatType.None:
            case StickerFormatType.Png:
            case StickerFormatType.Apng:
                return "png";
            case StickerFormatType.Lottie:
                return "lottie";
            case StickerFormatType.Gif:
                return "gif";
            default:
                throw new ArgumentException(nameof(format));
        }
    }

    [Cmd]
    [OwnerOnly]
    public async Task ServerList(int page = 1)
    {
        page -= 1;

        if (page < 0)
            return;

        var allGuilds = _client.Guilds
            .OrderBy(g => g.Name)
            .ToList();

        await Response()
            .Paginated()
            .Items(allGuilds)
            .PageSize(9)
            .CurrentPage(page)
            .Page((guilds, _) =>
            {
                if (!guilds.Any())
                {
                    return CreateEmbed()
                        .WithDescription(GetText(strs.listservers_none))
                        .WithErrorColor();
                }

                var embed = CreateEmbed()
                    .WithOkColor();
                foreach (var guild in guilds)
                    embed.AddField(guild.Name, GetText(strs.listservers(guild.Id, guild.MemberCount, guild.OwnerId)));

                return embed;
            })
            .SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public Task ShowEmbed(ulong messageId)
        => ShowEmbed((ITextChannel)ctx.Channel, messageId);

    [Cmd]
    [RequireContext(ContextType.Guild)]
    public async Task ShowEmbed(ITextChannel ch, ulong messageId)
    {
        var user = (IGuildUser)ctx.User;
        var perms = user.GetPermissions(ch);
        if (!perms.ReadMessageHistory || !perms.ViewChannel)
        {
            await Response().Error(strs.insuf_perms_u).SendAsync();
            return;
        }

        var msg = await ch.GetMessageAsync(messageId);
        if (msg is null)
        {
            await Response().Error(strs.msg_not_found).SendAsync();
            return;
        }

        if (!msg.Embeds.Any())
        {
            await Response().Error(strs.not_found).SendAsync();
            return;
        }

        var json = new SmartEmbedTextArray()
        {
            Content = msg.Content,
            Embeds = msg.Embeds
                .Map(x => new SmartEmbedArrayElementText(x))
        }.ToJson(_showEmbedSerializerOptions);

        await Response().Confirm(Format.Code(json, "json").Replace("](", "]\\(")).SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.Administrator)]
    [Ratelimit(3600)]
    public async Task SaveChat(int cnt)
    {
        if (!BotPolicy.IsRealOwner(_creds, ctx.Message) && cnt > 1000)
            return;

        var msgs = new List<IMessage>(cnt);
        await foreach (var dled in ctx.Channel.GetMessagesAsync(cnt))
            msgs.AddRange(dled);

        var title = $"Chatlog-{ctx.Guild.Name}/#{ctx.Channel.Name}-{DateTime.Now}.txt";
        var grouping = msgs.GroupBy(x => $"{x.GetCreationDate().Date:dd.MM.yyyy}")
            .Select(g => new
            {
                date = g.Key,
                messages = g.OrderBy(x => x.GetCreationDate())
                    .Select(s =>
                    {
                        var msg = $"【{s.Timestamp:HH:mm:ss}】{s.Author}:";
                        if (string.IsNullOrWhiteSpace(s.ToString()))
                        {
                            if (s.Attachments.Any())
                            {
                                msg += "FILES_UPLOADED: "
                                       + string.Join("\n", s.Attachments.Select(x => x.Url));
                            }
                            else if (s.Embeds.Any())
                            {
                                msg += "EMBEDS: "
                                       + string.Join("\n--------\n",
                                           s.Embeds.Select(x
                                               => $"Description: {x.Description}"));
                            }
                        }
                        else
                            msg += s.ToString();

                        return msg;
                    })
            });
        await using var stream = await FluxerLinks.WriteFile(JsonConvert.SerializeObject(grouping, Formatting.Indented), ctx.Guild.Id).ToStream();
        await ctx.User.SendFileAsync(stream, title, title);
    }

    [Cmd]
    [Ratelimit(3)]
    public async Task Ping()
    {
        var sw = Stopwatch.StartNew();
        var msg = await Response().Text("🏓").SendAsync();
        sw.Stop();
        msg.DeleteAfter(0);

        await Response()
            .Confirm($"{Format.Bold(ctx.User.ToString())} 🏓 {(int)sw.Elapsed.TotalMilliseconds}ms")
            .SendAsync();
    }

    [Cmd]
    [RequireContext(ContextType.Guild)]
    [UserPerm(GuildPerm.ManageMessages)]
    public async Task VerboseError(bool? newstate = null)
    {
        var state = await _veService.ToggleVerboseErrors(ctx.Guild.Id, newstate);

        if (state)
            await Response().Confirm(strs.verbose_errors_enabled).SendAsync();
        else
            await Response().Confirm(strs.verbose_errors_disabled).SendAsync();
    }

    [Cmd]
    public async Task Afk([Leftover] string? text = null)
    {
        text = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        if (text?.Length > AfkService.MAX_TEXT_LENGTH)
        {
            await Response().Error(strs.afk_too_long(AfkService.MAX_TEXT_LENGTH)).SendAsync();
            return;
        }

        var succ = await _afkService.SetAfkAsync(ctx.User.Id, ctx.Message.GetCreationDate(), text);

        if (succ)
        {
            await Response()
                .Confirm(strs.afk_set)
                .SendAsync();
        }
    }

    [Cmd]
    public async Task Snipe()
    {
        if (ctx.Message.ReferencedMessage is not { } msg)
        {
            var msgs = await ctx.Channel.GetMessagesAsync(ctx.Message, Direction.Before, 3).FlattenAsync();
            msg = msgs.FirstOrDefault(x
                => !string.IsNullOrWhiteSpace(x.Content) ||
                   (x.Attachments.FirstOrDefault()?.Width is not null)) as IUserMessage;

            if (msg is null)
                return;
        }

        var eb = CreateEmbed()
            .WithOkColor()
            .WithDescription(msg.Content)
            .WithAuthor(msg.Author)
            .WithTimestamp(msg.Timestamp)
            .WithImageUrl(msg.Attachments.FirstOrDefault()?.Url)
            .WithFooter(GetText(strs.sniped_by(ctx.User.ToString())), ctx.User.GetDisplayAvatarUrl());

        ctx.Message.DeleteAfter(1);
        await Response().Embed(eb).SendAsync();
    }

}