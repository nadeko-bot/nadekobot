using System.Collections.ObjectModel;
using NadekoBot.Modules.Administration;

namespace NadekoBot.Extensions;

public sealed partial class ResponseBuilder
{
    private ICommandContext? ctx;
    private IMessageChannel? channel;
    private IUser? user;
    private IUserMessage? msg;
    
    private string? plainText;
    private IReadOnlyCollection<EmbedBuilder>? embeds;
    private bool sanitizeMentions = true;
    private AllowedMentions? allowedMentions;
    private LocStr? locTxt;
    private object[] locParams = [];
    private bool shouldReply = true;
    private readonly IBotStrings _bs;
    private readonly IMessageSenderService _sender;
    private EmbedBuilder? embedBuilder;
    private List<NadekoInteractionBase>? inters;
    private Stream? fileStream;
    private string? fileName;
    private IReadOnlyCollection<FileAttachment>? files;
    private RequestOptions? filesOptions;
    private EmbedColor color = EmbedColor.Ok;
    private LocStr? embedLocDesc;
    private bool splitOnOverflow;
    private MessageComponent? layout;
    private MessageComponent? components;

    public DiscordSocketClient Client { get; set; }

    public ResponseBuilder(IBotStrings bs, IMessageSenderService sender, DiscordSocketClient client)
    {
        _bs = bs;
        _sender = sender;
        Client = client;
    }


    private MessageReference? CreateMessageReference(IMessageChannel targetChannel)
    {
        if (!shouldReply)
            return null;

        var replyTo = msg ?? ctx?.Message;
        // what message are we replying to
        if (replyTo is null)
            return null;

        // we have to have a channel where we are sending the message in order to know whether we can reply to it
        if (targetChannel.Id != replyTo.Channel.Id)
            return null;

        return new(replyTo.Id,
            replyTo.Channel.Id,
            (replyTo.Channel as ITextChannel)?.GuildId,
            failIfNotExists: false);
    }

    public async Task<ResponseMessageModel> BuildAsync(bool ephemeral)
    {
        if (layout is not null)
            EnsureOnlyLayoutInternal();

        var targetChannel = await InternalResolveChannel() ?? throw new ArgumentNullException(nameof(channel));
        var msgReference = CreateMessageReference(targetChannel);

        // Fluxer has no buttons. Each one which stays has a command that does the same.
        if (FluxerIdMap.IsFluxer(targetChannel.Id))
        {
            inters = null;
            components = null;
        }

        if (layout is not null)
        {
            return new()
            {
                TargetChannel = targetChannel,
                MessageReference = msgReference,
                User = user ?? ctx?.User,
                SanitizeMentions = allowedMentions ?? AllowedMentions.None,
                Ephemeral = ephemeral,
                Layout = layout
            };
        }

        var txt = GetText(locTxt, targetChannel);

        if (embedLocDesc is LocStr ls)
        {
            InternalCreateEmbed(null, GetText(ls, targetChannel));
        }

        if (embedBuilder is not null)
            PaintEmbedInternal(embedBuilder);

        var finalEmbed = embedBuilder?.Build();


        var buildModel = new ResponseMessageModel()
        {
            TargetChannel = targetChannel,
            MessageReference = msgReference,
            Text = txt,
            User = user ?? ctx?.User,
            Embed = finalEmbed,
            Embeds = embeds?.Map(x => x.Build()),
            SanitizeMentions = allowedMentions
                               ?? (sanitizeMentions ? new(AllowedMentionTypes.Users) : AllowedMentions.All),
            Ephemeral = ephemeral,
            InteractionGroup = inters is { Count: > 0 }
                ? new NadekoInteractionGroup(inters.ToArray())
                : null
        };

        return buildModel;
    }

    // Discord refuses text or an embed in a V2 message, and a handler would clear its components.
    private void EnsureOnlyLayoutInternal()
    {
        if (locTxt is not null
            || plainText is not null
            || embedLocDesc is not null
            || embedBuilder is not null
            || embeds is not null
            || fileStream is not null
            || files is not null
            || components is not null
            || inters is { Count: > 0 })
            throw new InvalidOperationException("A layout message cannot have text, an embed, a file or an interaction handler.");
    }

    public Task<IUserMessage> SendAsync(bool ephemeral = false)
        => SendInternalAsync(ephemeral, null);

    // A split send returns only the last part, so this also collects the ids of the earlier parts.
    public Task<IUserMessage> SendAsync(List<ulong> sentIds)
        => SendInternalAsync(false, sentIds);

    private async Task<IUserMessage> SendInternalAsync(bool ephemeral, List<ulong>? sentIds)
    {
        var model = await BuildAsync(ephemeral);

        var sent = splitOnOverflow
            ? await SendSplitAsync(model, sentIds)
            : await SendAsync(model);

        sentIds?.Add(sent.Id);
        return sent;
    }

    public async Task<IUserMessage> SendAsync(ResponseMessageModel model)
    {
        if (model.Layout is { } layoutComponents)
        {
            var layoutMsg = await model.TargetChannel.SendMessageAsync(
                components: layoutComponents,
                allowedMentions: model.SanitizeMentions,
                messageReference: model.MessageReference);

            RecordOutputInternal(layoutMsg);
            return layoutMsg;
        }

        var msgComponents = model.InteractionGroup?.CreateComponent() ?? components;

        IUserMessage sentMsg;
        if (fileStream is Stream stream)
        {
            sentMsg = await model.TargetChannel.SendFileAsync(stream,
                filename: fileName,
                model.Text,
                embed: model.Embed,
                components: msgComponents,
                allowedMentions: model.SanitizeMentions,
                messageReference: model.MessageReference);
        }
        else if (files is not null)
        {
            sentMsg = await model.TargetChannel.SendFilesAsync(files,
                model.Text,
                embed: model.Embed,
                embeds: model.Embeds,
                components: msgComponents,
                allowedMentions: model.SanitizeMentions,
                messageReference: model.MessageReference,
                options: filesOptions);
        }
        else
        {
            sentMsg = await model.TargetChannel.SendMessageAsync(
                model.Text,
                embed: model.Embed,
                embeds: model.Embeds,
                components: msgComponents,
                allowedMentions: model.SanitizeMentions,
                messageReference: model.MessageReference);
        }

        RecordOutputInternal(sentMsg);

        if (model.InteractionGroup is not null)
        {
            await model.InteractionGroup.RunAsync(sentMsg);
        }

        return sentMsg;
    }

    private void RecordOutputInternal(IUserMessage sent)
    {
        if ((msg ?? ctx?.Message) is DoAsUserMessage { Output: { } output })
            output.Add(sent, color == EmbedColor.Error);
    }

    private async Task<IUserMessage> SendSplitAsync(ResponseMessageModel model, List<ulong>? sentIds)
    {
        if (model.Embed is { } embed && embed.Description?.Length > MessageSplitter.MAX_EMBED_DESC_LENGTH)
        {
            var chunks = new List<string>(2);
            MessageSplitter.Split(embed.Description, MessageSplitter.MAX_EMBED_DESC_LENGTH, chunks);

            for (var i = 0; i < chunks.Count - 1; i++)
            {
                var eb = new EmbedBuilder()
                    .WithColor(embed.Color ?? Color.Default)
                    .WithDescription(chunks[i]);

                var part = await model.TargetChannel.SendMessageAsync(
                    embed: eb.Build(),
                    allowedMentions: model.SanitizeMentions,
                    messageReference: i == 0 ? model.MessageReference : null);

                sentIds?.Add(part.Id);
                RecordOutputInternal(part);

                await Task.Delay(500);
            }

            var lastEb = embed.ToEmbedBuilder().WithDescription(chunks[^1]);
            var lastComponents = model.InteractionGroup?.CreateComponent() ?? components;

            var lastMsg = await model.TargetChannel.SendMessageAsync(
                model.Text,
                embed: lastEb.Build(),
                components: lastComponents,
                allowedMentions: model.SanitizeMentions);

            RecordOutputInternal(lastMsg);

            if (model.InteractionGroup is not null)
                await model.InteractionGroup.RunAsync(lastMsg);

            return lastMsg;
        }

        if (model.Text is { Length: > MessageSplitter.MAX_PLAIN_TEXT_LENGTH })
        {
            var chunks = new List<string>(2);
            MessageSplitter.Split(model.Text, MessageSplitter.MAX_PLAIN_TEXT_LENGTH, chunks);

            var firstMsg = await model.TargetChannel.SendMessageAsync(
                chunks[0],
                allowedMentions: model.SanitizeMentions,
                messageReference: model.MessageReference);

            RecordOutputInternal(firstMsg);

            IUserMessage lastMsg = firstMsg;
            for (var i = 1; i < chunks.Count; i++)
            {
                sentIds?.Add(lastMsg.Id);
                await Task.Delay(500);

                var lastComponents = i == chunks.Count - 1
                    ? model.InteractionGroup?.CreateComponent() ?? components
                    : null;

                lastMsg = await model.TargetChannel.SendMessageAsync(
                    chunks[i],
                    components: lastComponents,
                    allowedMentions: model.SanitizeMentions);

                RecordOutputInternal(lastMsg);
            }

            if (model.InteractionGroup is not null)
                await model.InteractionGroup.RunAsync(lastMsg);

            return lastMsg;
        }

        return await SendAsync(model);
    }

    private EmbedBuilder PaintEmbedInternal(EmbedBuilder eb)
        => color switch
        {
            EmbedColor.Ok => eb.WithOkColor(),
            EmbedColor.Pending => eb.WithPendingColor(),
            EmbedColor.Error => eb.WithErrorColor(),
            _ => throw new NotSupportedException()
        };

    private ulong? InternalResolveGuildId(IMessageChannel? targetChannel)
        => ctx?.Guild?.Id ?? (targetChannel as ITextChannel)?.GuildId;

    private async Task<IMessageChannel?> InternalResolveChannel()
    {
        if (user is not null)
        {
            var ch = await user.CreateDMChannelAsync();

            if (ch is not null)
            {
                return ch;
            }
        }

        return channel ?? ctx?.Channel ?? msg?.Channel;
    }

    private string? GetText(LocStr? locStr, IMessageChannel targetChannel)
    {
        var guildId = InternalResolveGuildId(targetChannel);
        return locStr is LocStr ls ? _bs.GetText(ls.Key, guildId, locParams) : plainText;
    }

    private string GetText(LocStr locStr, IMessageChannel targetChannel)
    {
        var guildId = InternalResolveGuildId(targetChannel);
        return _bs.GetText(locStr.Key, guildId, locStr.Params);
    }

    public ResponseBuilder Text(LocStr str)
    {
        locTxt = str;
        return this;
    }

    public ResponseBuilder Text(SmartText text)
    {
        if (text is SmartPlainText spt)
            plainText = spt.Text;
        else if (text is SmartEmbedTextArray ser)
        {
            plainText = ser.Content ?? plainText;
            embeds = ser.GetEmbedBuilders();
        }

        return this;
    }

    private void InternalCreateEmbed(
        string? title,
        string text,
        string? url = null,
        string? footer = null)
    {
        var eb = _sender.CreateEmbed(ctx?.Guild?.Id ??  (channel as ITextChannel)?.GuildId ?? (user as IGuildUser)?.GuildId)
            .WithDescription(text);

        if (!string.IsNullOrWhiteSpace(title))
            eb.WithTitle(title);

        if (!string.IsNullOrWhiteSpace(url))
            eb = eb.WithUrl(url);

        if (!string.IsNullOrWhiteSpace(footer))
            eb = eb.WithFooter(footer);

        embedBuilder = eb;
    }

    public ResponseBuilder Confirm(
        string? title,
        string text,
        string? url = null,
        string? footer = null)
    {
        InternalCreateEmbed(title, text, url, footer);
        color = EmbedColor.Ok;
        return this;
    }

    public ResponseBuilder Error(
        string? title,
        string text,
        string? url = null,
        string? footer = null)
    {
        InternalCreateEmbed(title, text, url, footer);
        color = EmbedColor.Error;
        return this;
    }

    public ResponseBuilder Pending(
        string? title,
        string text,
        string? url = null,
        string? footer = null)
    {
        InternalCreateEmbed(title, text, url, footer);
        color = EmbedColor.Pending;
        return this;
    }

    public ResponseBuilder Confirm(string text)
    {
        InternalCreateEmbed(null, text);
        color = EmbedColor.Ok;
        return this;
    }

    public ResponseBuilder Confirm(LocStr str)
    {
        embedLocDesc = str;
        color = EmbedColor.Ok;
        return this;
    }

    public ResponseBuilder Pending(string text)
    {
        InternalCreateEmbed(null, text);
        color = EmbedColor.Pending;
        return this;
    }

    public ResponseBuilder Pending(LocStr str)
    {
        embedLocDesc = str;
        color = EmbedColor.Pending;
        return this;
    }

    public ResponseBuilder Error(string text)
    {
        InternalCreateEmbed(null, text);
        color = EmbedColor.Error;
        return this;
    }

    public ResponseBuilder Error(LocStr str)
    {
        embedLocDesc = str;
        color = EmbedColor.Error;
        return this;
    }

    public ResponseBuilder UserBasedMentions(IGuildUser? permUser = null)
    {
        sanitizeMentions = !((InternalResolveUser() as IGuildUser ?? permUser)?.GuildPermissions.MentionEveryone ?? false);
        return this;
    }

    private IUser? InternalResolveUser()
        => ctx?.User ?? user ?? msg?.Author;

    public ResponseBuilder Embed(EmbedBuilder eb)
    {
        embedBuilder = eb;
        return this;
    }

    public ResponseBuilder Channel(IMessageChannel ch)
    {
        channel = ch;
        return this;
    }

    public ResponseBuilder Sanitize(bool shouldSantize = true)
    {
        sanitizeMentions = shouldSantize;
        allowedMentions = null;
        return this;
    }

    public ResponseBuilder Mentions(AllowedMentions mentions)
    {
        allowedMentions = mentions;
        return this;
    }

    public ResponseBuilder Context(ICommandContext context)
    {
        ctx = context;
        return this;
    }

    public ResponseBuilder Message(IUserMessage message)
    {
        msg = message;
        return this;
    }

    public ResponseBuilder User(IUser usr)
    {
        user = usr;
        return this;
    }

    public ResponseBuilder NoReply()
    {
        shouldReply = false;
        return this;
    }

    public ResponseBuilder Interaction(NadekoInteractionBase? interaction)
    {
        if (interaction is not null)
            (inters ??= []).Add(interaction);
        return this;
    }

    public ResponseBuilder Interactions(params NadekoInteractionBase[] interactions)
    {
        if (interactions.Length > 0)
            (inters ??= []).AddRange(interactions);
        return this;
    }

    // Components V2: the message has only components, for example a container with text displays and sections.
    public ResponseBuilder Layout(MessageComponent components)
    {
        layout = components;
        return this;
    }

    // Components which the command handles itself, for example a panel which edits its own message.
    public ResponseBuilder Components(MessageComponent messageComponents)
    {
        components = messageComponents;
        return this;
    }

    public ResponseBuilder Embeds(IReadOnlyCollection<EmbedBuilder> inputEmbeds)
    {
        embeds = inputEmbeds;
        return this;
    }

    public ResponseBuilder File(Stream stream, string name)
    {
        fileStream = stream;
        fileName = name;
        return this;
    }

    // The caller disposes the attachments.
    public ResponseBuilder Files(IReadOnlyCollection<FileAttachment> attachments, RequestOptions? options = null)
    {
        files = attachments;
        filesOptions = options;
        return this;
    }

    public ResponseBuilder Split(bool split = true)
    {
        splitOnOverflow = split;
        return this;
    }

    public PaginatedResponseBuilder Paginated()
        => new(this);
}

public class PaginatedResponseBuilder
{
    protected readonly ResponseBuilder _builder;

    public PaginatedResponseBuilder(ResponseBuilder builder)
    {
        _builder = builder;
    }

    public SourcedPaginatedResponseBuilder<T> Items<T>(IReadOnlyCollection<T> items)
        => new SourcedPaginatedResponseBuilder<T>(_builder)
            .Items(items);

    public SourcedPaginatedResponseBuilder<T> PageItems<T>(Func<int, Task<IReadOnlyCollection<T>>> items)
        => new SourcedPaginatedResponseBuilder<T>(_builder)
            .PageItems(items);
}

public sealed class SourcedPaginatedResponseBuilder<T> : PaginatedResponseBuilder
{
    private IReadOnlyCollection<T>? items;

    public Func<IReadOnlyList<T>, int, Task<EmbedBuilder>> PageFunc { get; private set; } = static delegate
    {
        return Task.FromResult<EmbedBuilder>(new());
    };

    public Func<int, Task<IReadOnlyCollection<T>>> ItemsFunc { get; set; } = static delegate
    {
        return Task.FromResult<IReadOnlyCollection<T>>(ReadOnlyCollection<T>.Empty);
    };

    public Func<int, Task<NadekoInteractionBase?>>? InteractionFunc { get; private set; }

    public int? Elems { get; private set; } = 1;
    public int ItemsPerPage { get; private set; } = 9;
    public bool AddPaginatedFooter { get; private set; } = true;
    public bool IsEphemeral { get; private set; }

    public int InitialPage { get; set; }

    public SourcedPaginatedResponseBuilder(ResponseBuilder builder)
        : base(builder)
    {
    }

    public SourcedPaginatedResponseBuilder<T> Items(IReadOnlyCollection<T> col)
    {
        items = col;
        Elems = col.Count;
        ItemsFunc = (i) => Task.FromResult(items.Skip(i * ItemsPerPage).Take(ItemsPerPage).ToArray() as IReadOnlyCollection<T>);
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> TotalElements(int i)
    {
        Elems = i;
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> PageItems(Func<int, Task<IReadOnlyCollection<T>>> func)
    {
        Elems = null;
        ItemsFunc = func;
        return this;
    }


    public SourcedPaginatedResponseBuilder<T> PageSize(int i)
    {
        ItemsPerPage = i;
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> CurrentPage(int i)
    {
        InitialPage = i;
        return this;
    }


    public SourcedPaginatedResponseBuilder<T> Page(Func<IReadOnlyList<T>, int, EmbedBuilder> pageFunc)
    {
        PageFunc = (xs, x) => Task.FromResult(pageFunc(xs, x));
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> Page(Func<IReadOnlyList<T>, int, Task<EmbedBuilder>> pageFunc)
    {
        PageFunc = pageFunc;
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> AddFooter(bool addFooter = true)
    {
        AddPaginatedFooter = addFooter;
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> Ephemeral()
    {
        IsEphemeral = true;
        return this;
    }


    public Task SendAsync()
    {
        var paginationSender = new ResponseBuilder.PaginationSender<T>(
            this,
            _builder);

        return paginationSender.SendAsync(IsEphemeral);
    }

    public SourcedPaginatedResponseBuilder<T> Interaction(Func<int, Task<NadekoInteractionBase?>> func)
    {
        InteractionFunc = func; //async (i) => await func(i);
        return this;
    }

    public SourcedPaginatedResponseBuilder<T> Interaction(NadekoInteractionBase inter)
    {
        InteractionFunc = _ => Task.FromResult<NadekoInteractionBase?>(inter);
        return this;
    }
}