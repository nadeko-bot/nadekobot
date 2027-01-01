using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NadekoBot.Common.Configs;
using NadekoBot.Db.Models;
using ExecuteResult = Discord.Commands.ExecuteResult;
using PreconditionResult = Discord.Commands.PreconditionResult;

namespace NadekoBot.Services;

public sealed partial class CommandHandler : INService, ICommandHandler
{
    private const float ONE_THOUSANDTH = 1.0f / 1000;
    private static readonly TimeSpan _discordOnlyReplyInterval = TimeSpan.FromSeconds(10);

    public event Func<IUserMessage, CommandInfo, Task> CommandExecuted = static delegate { return Task.CompletedTask; };
    public event Func<CommandInfo, ITextChannel?, string, Task> CommandErrored = static delegate { return Task.CompletedTask; };

    private readonly DiscordSocketClient _client;
    private readonly CommandService _commandService;
    private readonly BotConfigService _bcs;
    private readonly IBehaviorHandler _behaviorHandler;
    private readonly IServiceProvider _services;
    private readonly ShardData _shardData;
    private readonly IntentState _intents;

    private ConcurrentDictionary<ulong, string> _prefixes = new();

    private readonly DbService _db;

    public CommandHandler(
        DiscordSocketClient client,
        DbService db,
        CommandService commandService,
        BotConfigService bcs,
        IBehaviorHandler behaviorHandler,
        IServiceProvider services,
        ShardData shardData,
        IntentState intents)
    {
        _intents = intents;
        _client = client;
        _commandService = commandService;
        _bcs = bcs;
        _behaviorHandler = behaviorHandler;
        _db = db;
        _services = services;
        _shardData = shardData;
    }

    public async Task InitializeAsync()
    {
        await using var uow = _db.GetDbContext();
        _prefixes = await uow.GetTable<GuildConfig>()
            .Where(Queries.GuildOnShard<GuildConfig>(x => x.GuildId, _shardData))
            .Where(x => x.Prefix != null)
            .ToListAsyncLinqToDB()
            .Pipe(x => x.ToDictionary(x => x.GuildId, x => x.Prefix!).ToConcurrent());
    }

    public string GetPrefix(IGuild? guild)
        => GetPrefix(guild?.Id);

    public string GetPrefix(ulong? id = null)
    {
        if (id is null || !_prefixes.TryGetValue(id.Value, out var prefix))
            return _bcs.Data.Prefix;

        return prefix;
    }

    public string SetDefaultPrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            throw new ArgumentNullException(nameof(prefix));

        _bcs.ModifyConfig(bs =>
        {
            bs.Prefix = prefix;
        });

        return prefix;
    }

    public string SetPrefix(IGuild guild, string prefix)
    {
        ArgumentNullException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentNullException.ThrowIfNull(guild);

        using (var uow = _db.GetDbContext())
        {
            var gc = uow.GuildConfigsForId(guild.Id, set => set);
            gc.Prefix = prefix;
            uow.SaveChanges();
        }

        _prefixes[guild.Id] = prefix;

        return prefix;
    }

    public async Task RemovePrefixAsync(ulong guildId)
    {
        await using (var ctx = _db.GetDbContext())
        {
            await ctx.GetTable<GuildConfig>()
                .Where(x => x.GuildId == guildId)
                .Set(x => x.Prefix, (string?)null)
                .UpdateAsync();
        }

        _prefixes.TryRemove(guildId, out _);
    }

    public async Task ExecuteExternal(ulong? guildId, ulong channelId, string commandText)
    {
        if (guildId is not null)
        {
            var guild = _client.GetGuild(guildId.Value);
            if (guild?.GetChannel(channelId) is not SocketTextChannel channel)
            {
                Log.Warning("Channel for external execution not found");
                return;
            }

            try
            {
                IUserMessage msg = await channel.SendMessageAsync(commandText);
                msg = (IUserMessage)await channel.GetMessageAsync(msg.Id);
                await TryRunCommand(guild, channel, msg);
                //msg.DeleteAfter(5);
            }
            catch { }
        }
    }

    public Task StartHandling()
    {
        _client.MessageReceived += MessageReceivedHandler;
        return Task.CompletedTask;
    }

    private void LogSuccessfulExecution(IUserMessage usrMsg, ITextChannel? channel, int interceptMs, int totalMs)
    {
        var outputType = _bcs.ConsoleOutputType;

        if (outputType == ConsoleOutputType.Normal)
        {
            Log.Information("""
                            Command Executed after {ExecTime}s
                            	User: {User}
                            	Server: {Server}
                            	Channel: {Channel}
                            	Message: {Message}
                            """,
                string.Create(null, stackalloc char[32],
                    $"{interceptMs * ONE_THOUSANDTH:F3}/{totalMs * ONE_THOUSANDTH:F3}"),
                usrMsg.Author + " [" + usrMsg.Author.Id + "]",
                channel is null ? "PRIVATE" : channel.Guild.Name + " [" + channel.Guild.Id + "]",
                channel is null ? "PRIVATE" : channel.Name + " [" + channel.Id + "]",
                usrMsg.Content);
        }
        else if (outputType == ConsoleOutputType.Simple)
        {
            Log.Information("Succ | g:{GuildId} | c: {ChannelId} | u: {UserId} | msg: {Message}",
                channel?.Guild.Id.ToString() ?? "-",
                channel?.Id.ToString() ?? "-",
                usrMsg.Author.Id.ToString(),
                usrMsg.Content.TrimTo(10));
        }
    }

    private void LogErroredExecution(
        string errorMessage,
        IUserMessage usrMsg,
        ITextChannel? channel,
        int interceptMs,
        int totalMs)
    {
        var outputType = _bcs.ConsoleOutputType;

        if (outputType == ConsoleOutputType.Normal)
        {
            Log.Warning("""
                        Command Errored after {ExecTime}s
                        	User: {User}
                        	Server: {Guild}
                        	Channel: {Channel}
                        	Message: {Message}
                        	Error: {ErrorMessage}
                        """,
                string.Create(null, stackalloc char[32],
                    $"{interceptMs * ONE_THOUSANDTH:F3}/{totalMs * ONE_THOUSANDTH:F3}"),
                usrMsg.Author + " [" + usrMsg.Author.Id + "]",
                channel is null ? "DM" : channel.Guild.Name + " [" + channel.Guild.Id + "]",
                channel is null ? "DM" : channel.Name + " [" + channel.Id + "]",
                usrMsg.Content,
                errorMessage);
        }
        else if (outputType == ConsoleOutputType.Simple)
        {
            Log.Warning("""
                        Err | g:{GuildId} | c: {ChannelId} | u: {UserId} | msg: {Message}
                        	Err: {ErrorMessage}
                        """,
                channel?.Guild.Id.ToString() ?? "-",
                channel?.Id.ToString() ?? "-",
                usrMsg.Author.Id,
                usrMsg.Content.TrimTo(10),
                errorMessage);
        }
    }

    private Task MessageReceivedHandler(SocketMessage msg)
    {
        if (_bcs.Data.IgnoreOtherBots)
        {
            if (msg.Author.IsBot)
                return Task.CompletedTask;
        }
        else if (msg.Author.Id == _client.CurrentUser.Id)
            return Task.CompletedTask;

        if (msg is not SocketUserMessage usrMsg)
            return Task.CompletedTask;

        Task.Run(async () =>
        {
            try
            {
                var channel = msg.Channel;
                var guild = (msg.Channel as SocketTextChannel)?.Guild;

                await TryRunCommand(guild, channel, usrMsg);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error in CommandHandler");
                if (ex.InnerException is not null)
                    Log.Warning(ex.InnerException, "Inner Exception of the error in CommandHandler");
            }
        });

        return Task.CompletedTask;
    }

    public async Task<CommandRunResult> TryRunCommand(SocketGuild? guild, ISocketMessageChannel channel, IUserMessage usrMsg)
    {
        var startTime = Environment.TickCount;

        var intercepted = await _behaviorHandler.RunExecOnMessageAsync(guild, usrMsg);
        if (intercepted)
            return new(CommandRunStatus.Intercepted);

        var interceptTime = Environment.TickCount - startTime;

        var transformInput = usrMsg.Content;
        if (!_intents.MessageContent
            && MentionPrefix.TryGetText(transformInput, _client.CurrentUser.Id, out var afterMention))
            transformInput = afterMention;

        var cmdMsg = await _behaviorHandler.RunInputTransformersAsync(guild, usrMsg, transformInput);
        var messageContent = cmdMsg.Content;

        var prefix = GetPrefix(guild?.Id);
        if (!_intents.MessageContent
            && MentionPrefix.TryStrip(messageContent, _client.CurrentUser.Id, prefix, out var mentioned))
            messageContent = mentioned;

        var isPrefixCommand = messageContent.StartsWith(".prefix", StringComparison.OrdinalIgnoreCase);
        // execute the command and measure the time it took
        if (isPrefixCommand || messageContent.StartsWith(prefix, StringComparison.Ordinal))
        {
            var context = new CommandContext(_client, cmdMsg);
            var (success, error, info, status) = await ExecuteCommandAsync(context,
                messageContent,
                isPrefixCommand ? 1 : prefix.Length,
                _services,
                MultiMatchHandling.Best);

            startTime = Environment.TickCount - startTime;

            // if a command is found
            if (info is not null)
            {
                // if it successfully executed
                if (success)
                {
                    LogSuccessfulExecution(usrMsg, channel as ITextChannel, interceptTime, startTime);
                    await CommandExecuted(usrMsg, info);
                    await _behaviorHandler.RunPostCommandAsync(context, info.Module.GetTopLevelModule().Name, info);
                    return new(status, error, info);
                }

                // if it errored
                if (error is not null)
                {
                    error = HumanizeError(error);
                    LogErroredExecution(error, usrMsg, channel as ITextChannel, interceptTime, startTime);

                    if (string.Equals(error, DiscordOnlyAttribute.REASON, StringComparison.Ordinal))
                    {
                        // The permissions of the server can forbid an answer in this channel.
                        if (!await _behaviorHandler.RunPreCommandAsync(context, info))
                            await ReplyDiscordOnlyInternalAsync(context);
                    }
                    else if (guild is not null)
                        await CommandErrored(info, channel as ITextChannel, error);

                    return new(status, error, info);
                }

                // A pre-command behavior (permissions, cooldown, filter) stopped it.
                await _behaviorHandler.RunOnNoCommandAsync(guild, usrMsg);
                return new(status, null, info);
            }
        }

        await _behaviorHandler.RunOnNoCommandAsync(guild, usrMsg);
        return new(CommandRunStatus.NotFound);
    }

    // Members of a Discord server know these commands, so many can try one at the same time.
    private async Task ReplyDiscordOnlyInternalAsync(ICommandContext context)
    {
        var key = new TypedKey<bool>($"discordonly:{context.Channel.Id}");
        if (!await _services.GetRequiredService<IBotCache>().AddAsync(key, true, _discordOnlyReplyInterval, overwrite: false))
            return;

        try
        {
            await _services.GetRequiredService<IMessageSenderService>()
                .Response(context)
                .Error(strs.discord_only)
                .SendAsync();
        }
        catch (HttpException ex)
        {
            Log.Information("Could not answer in channel {ChannelId}: {Status}", context.Channel.Id, (int)ex.HttpCode);
        }
    }

    private string HumanizeError(string error)
    {
        if (error.Contains("parse int", StringComparison.OrdinalIgnoreCase)
            || error.Contains("parse float", StringComparison.OrdinalIgnoreCase))
            return "Invalid number specified. Make sure you're specifying parameters in the correct order.";

        return error;
    }

}