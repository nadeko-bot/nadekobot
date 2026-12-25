#nullable disable
using System.Globalization;

// ReSharper disable InconsistentNaming

namespace NadekoBot.Common;

[UsedImplicitly(ImplicitUseTargetFlags.Default
                | ImplicitUseTargetFlags.WithInheritors
                | ImplicitUseTargetFlags.WithMembers)]
public abstract class NadekoModule : ModuleBase
{
    protected CultureInfo Culture { get; set; }

    // Injected by Discord.net
    public IBotStrings Strings { get; set; }
    public ICommandHandler _cmdHandler { get; set; }
    public ILocalization _localization { get; set; }
    public INadekoInteractionService _inter { get; set; }
    public IReplacementService repSvc { get; set; }
    public IMessageSenderService _sender { get; set; }
    public IntentState Intents { get; set; }

    private const int MAX_TYPED_CHOICES = 20;
    private const int MAX_TYPED_CHOICE_CHARS = 150;

    private static readonly ConcurrentDictionary<(ulong UserId, ulong ChannelId), CancellationTokenSource> _typedPrompts = new();

    protected string prefix
        => _cmdHandler.GetPrefix(ctx.Guild);

    protected ICommandContext ctx
        => Context;

    /// <summary>False on Fluxer, which has no buttons, menus and forms.</summary>
    protected bool HasButtons
        => !FluxerIdMap.IsFluxer(ctx.Client.CurrentUser.Id);

    protected EmbedBuilder CreateEmbed()
        => _sender.CreateEmbed(ctx.Guild?.Id);
    
    public ResponseBuilder Response()
        => new ResponseBuilder(Strings, _sender, (DiscordSocketClient)ctx.Client)
            .Context(ctx);

    protected override void BeforeExecute(CommandInfo command)
        => Culture = _localization.GetCultureInfo(ctx.Guild?.Id);

    protected string GetText(in LocStr data)
        => Strings.GetText(data, Culture);

    // localized normal
    public async Task<bool> PromptUserConfirmAsync(EmbedBuilder embed)
    {
        embed.WithPendingColor();

        if (!HasButtons)
            return await PromptTypedConfirmInternalAsync(embed);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var yesBtn = _inter.Create(ctx.User.Id,
            new ButtonBuilder(
                label: GetText(strs.prompt_yes),
                customId: "prompt:yes",
                emote: new Emoji("\u2705"),
                style: ButtonStyle.Success),
            static async (smc, state) =>
            {
                state.TrySetResult(true);
                await smc.DeferAsync();
            },
            in tcs);

        var noBtn = _inter.Create(ctx.User.Id,
            new ButtonBuilder(
                label: GetText(strs.prompt_no),
                customId: "prompt:no",
                emote: new Emoji("\u274C"),
                style: ButtonStyle.Danger),
            static async (smc, state) =>
            {
                state.TrySetResult(false);
                await smc.DeferAsync();
            },
            in tcs);

        await Response().Embed(embed).Interactions(yesBtn, noBtn).SendAsync();

        if (await Task.WhenAny(tcs.Task, Task.Delay(30_000)) != tcs.Task)
            return false;

        return tcs.Task.Result;
    }

    private async Task<bool> PromptTypedConfirmInternalAsync(EmbedBuilder embed)
    {
        embed.WithFooter(GetText(strs.prompt_type_yes));
        var answer = await PromptTypedInternalAsync(embed, static x => x.ToLowerInvariant() is "yes" or "no");
        return string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Shows a numbered list, and the member types the number of one entry. Returns null without a choice.</summary>
    protected async Task<T> PickTypedAsync<T>(string title, IReadOnlyList<T> items, Func<T, string> format)
        where T : class
    {
        var count = Math.Min(items.Count, MAX_TYPED_CHOICES);
        var lines = items.Take(count).Select((x, i) => $"`{i + 1}.` {format(x).TrimTo(MAX_TYPED_CHOICE_CHARS)}");
        if (items.Count > count)
            lines = lines.Append($"… +{items.Count - count}");

        var embed = CreateEmbed()
                    .WithPendingColor()
                    .WithTitle(title)
                    .WithDescription(string.Join('\n', lines))
                    .WithFooter(GetText(strs.prompt_type_number(count)));

        var answer = await PromptTypedInternalAsync(embed, x => int.TryParse(x, out var n) && n >= 1 && n <= count);
        return answer is null ? null : items[int.Parse(answer) - 1];
    }

    private async Task<string> PromptTypedInternalAsync(EmbedBuilder embed, Func<string, bool> validate)
    {
        // The answer does not name its question, so only the newest question of the member stays open.
        var key = (ctx.User.Id, ctx.Channel.Id);
        var cancel = new CancellationTokenSource();
        _typedPrompts.AddOrUpdate(key,
            static (_, x) => x,
            static (_, old, x) =>
            {
                old.Cancel();
                return x;
            },
            cancel);
        try
        {
            await Response().Embed(embed).SendAsync();
            var answer = await GetUserInputAsync(ctx.User.Id,
                ctx.Channel.Id,
                x => validate(x.Trim()),
                30_000,
                cancel.Token,
                allowDm: true);

            return cancel.IsCancellationRequested ? null : answer?.Trim();
        }
        finally
        {
            _typedPrompts.TryRemove(new(key, cancel));
        }
    }

    // TypeConverter typeConverter = TypeDescriptor.GetConverter(propType); ?
    public async Task<string> GetUserInputAsync(
        ulong userId,
        ulong channelId,
        Func<string, bool> validate = null,
        int timeoutMs = 10000,
        CancellationToken cancel = default,
        bool allowDm = false)
    {
        var userInputTask = new TaskCompletionSource<string>();
        var dsc = (DiscordSocketClient)ctx.Client;
        try
        {
            dsc.MessageReceived += MessageReceived;

            // A cancelled delay completes as cancelled, so WhenAny returns it and the wait ends.
            if (await Task.WhenAny(userInputTask.Task, Task.Delay(timeoutMs, cancel)) != userInputTask.Task)
                return null;

            return await userInputTask.Task;
        }
        finally
        {
            dsc.MessageReceived -= MessageReceived;
        }

        Task MessageReceived(SocketMessage arg)
        {
            _ = Task.Run(() =>
            {
                if (arg is not SocketUserMessage userMsg
                    || !(userMsg.Channel is ITextChannel || (allowDm && userMsg.Channel is IDMChannel))
                    || userMsg.Author.Id != userId
                    || userMsg.Channel.Id != channelId)
                    return Task.CompletedTask;

                var input = MentionPrefix.ReadPromptInput(userMsg.Content, dsc.CurrentUser.Id, Intents.MessageContent);
                if (input is null || (validate is not null && !validate(input)))
                    return Task.CompletedTask;

                // The bot cannot delete the message of the other person in a DM.
                if (userInputTask.TrySetResult(input) && userMsg.Channel is ITextChannel)
                    userMsg.DeleteAfter(1);

                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        }
    }

    // The setting stays, so the feature works again once Discord allows the intent.
    protected async Task WarnIfNoMessageContentAsync(string command)
    {
        if (!Intents.MessageContent)
            await Response().Pending(strs.intent_missing_message_content(Format.Code(prefix + command))).SendAsync();
    }

    protected async Task WarnIfNoMembersAsync(string command)
    {
        if (!Intents.Members)
            await Response().Pending(strs.intent_missing_members(Format.Code(prefix + command))).SendAsync();
    }

    protected async Task<bool> RefuseWithoutMessageContentAsync(string command)
    {
        if (Intents.MessageContent)
            return false;

        await Response().Error(strs.intent_missing_message_content(Format.Code(prefix + command))).SendAsync();
        return true;
    }

    // Without Message Content, Discord sends the answer only when it pings the bot.
    protected string WithPromptReplyHint(string text)
        => Intents.MessageContent ? text : text + "\n" + GetText(strs.prompt_reply_hint);

    protected string PromptReplyHintOrNull()
        => Intents.MessageContent ? null : GetText(strs.prompt_reply_hint);

    protected async Task<bool> CheckRoleHierarchy(IGuildUser target)
    {
        var curUser = ((SocketGuild)ctx.Guild).CurrentUser;
        var ownerId = ctx.Guild.OwnerId;
        var modMaxRole = ((IGuildUser)ctx.User).GetRoles().Max(r => r.Position);
        var targetMaxRole = target.GetRoles().Max(r => r.Position);
        var botMaxRole = curUser.GetRoles().Max(r => r.Position);
        // bot can't punish a user who is higher in the hierarchy. Discord will return 403
        // moderator can be owner, in which case role hierarchy doesn't matter
        // otherwise, moderator has to have a higher role
        if (botMaxRole <= targetMaxRole
            || (ctx.User.Id != ownerId && targetMaxRole >= modMaxRole)
            || target.Id == ownerId)
        {
            await Response().Error(strs.hierarchy).SendAsync();
            return false;
        }

        return true;
    }

    protected async Task<bool> CheckRoleHierarchy(IRole role)
    {
        var botUser = ((SocketGuild)ctx.Guild).CurrentUser;
        var ownerId = ctx.Guild.OwnerId;
        var modMaxRole = ((IGuildUser)ctx.User).GetRoles().Max(r => r.Position);
        var botMaxRole = botUser.GetRoles().Max(r => r.Position);

        // role must be lower than the bot role
        // and the mod must have a higher role
        if (botMaxRole <= role.Position
            || (ctx.User.Id != ownerId && role.Position >= modMaxRole))
        {
            await Response().Error(strs.hierarchy).SendAsync();
            return false;
        }

        return true;
    }
}

public abstract class NadekoModule<TService> : NadekoModule
{
    public TService _service { get; set; }
}