#nullable disable
using DryIoc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NadekoBot.Common.Configs;
using NadekoBot.Common.ModuleBehaviors;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using RunMode = Discord.Commands.RunMode;

namespace NadekoBot;

public sealed class Bot : IBot
{
    public DiscordSocketClient Client { get; }

    public IContainer Services { get; private set; }

    public int ShardId { get; }

    private readonly IBotCreds _creds;
    private readonly CommandService _commandService;
    private readonly DbService _db;

    private readonly IBotCredsProvider _credsProvider;

    private readonly Assembly[] _loadedAssemblies;
    private readonly Action<IContainer> _configureServices;
    // private readonly InteractionService _interactionService;

    public IntentState Intents { get; }

    private readonly bool _startKnewFlags;
    private int _refusedIntents;

    private readonly ShardData _shard;

    // The Discord side when this is the Fluxer side of the same program. Both use its database, cache and messages.
    private readonly Bot _main;

    // With a second platform in the program, a failure on this side must not stop the other one.
    private readonly bool _exitsOnFailure;

    private readonly FluxerInstance _fluxer;

    /// <summary>One list for both sides.</summary>
    public AccountLinks Links { get; }

    private readonly TaskCompletionSource _servicesLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A host which read the application's flags passes the privileged intents which Discord allows; null asks for all.
    public Bot(int shardId, int? totalShards, Action<IContainer> configureServices = null, IntentState intents = null)
        : this(shardId, CreateCredsProvider(shardId, totalShards, false), configureServices, intents, exitsOnRefusedIntents: false)
    {
    }

    // The self-hosted program: asks only for the intents which Discord allows, and exits when Discord refuses one.
    public static async Task<Bot> CreateAsync(int shardId, BotCredsProvider credsProvider, bool exitsOnFailure)
    {
        var creds = credsProvider.GetCreds();

        // Coordinated shards ask for all intents, so one bad answer from Discord cannot turn off features on a shard.
        var coordinated = IsCoordinated;
        var intents = creds.UsePrivilegedIntents && !coordinated
            ? await SelfHostIntents.ReadAsync(creds.Token)
            : null;

        return new Bot(shardId, credsProvider, null, intents, exitsOnRefusedIntents: !coordinated, exitsOnFailure);
    }

    /// <summary>The Fluxer side. Without a Discord side it does all the work of the program.</summary>
    public static Bot CreateFluxer(BotCredsProvider credsProvider, FluxerInstance instance, Bot main)
    {
        var links = main?.Links ?? new AccountLinks();
        return new(0, new FluxerCredsProvider(credsProvider, links), null, null, false, main is null, instance, main, links);
    }

    public static BotCredsProvider CreateCredsProvider(int shardId, int? totalShards, bool supportsFluxer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(shardId, 0);
        LogSetup.SetupLogger(shardId, null);
        return new BotCredsProvider(totalShards, supportsFluxer);
    }

    public static bool IsCoordinated
        => Environment.GetEnvironmentVariable("NADEKOBOT_IS_COORDINATED") == "1";

    private Bot(
        int shardId,
        IBotCredsProvider credsProvider,
        Action<IContainer> configureServices,
        IntentState intents,
        bool exitsOnRefusedIntents,
        bool exitsOnFailure = true,
        FluxerInstance fluxer = null,
        Bot main = null,
        AccountLinks links = null)
    {
        Links = links ?? new AccountLinks();
        _fluxer = fluxer;
        _configureServices = configureServices;
        ShardId = shardId;
        _credsProvider = credsProvider;
        _creds = _credsProvider.GetCreds();
        _startKnewFlags = intents is not null;
        _exitsOnFailure = exitsOnFailure;
        _main = main;
        _shard = new(_creds.TotalShards,
            shardId,
            fluxer is null ? BotPlatform.Discord : BotPlatform.Fluxer,
            shardId == 0 && main is null);

        if (main is null)
        {
            LogSetup.SetupLogger(shardId, _creds);
            Log.Information("Pid: {ProcessId}", Environment.ProcessId);
        }

        _db = main?._db ?? new NadekoDbService(_credsProvider);

        var messageCacheSize =
#if GLOBAL_NADEKO
            0;
#else
            50;
#endif

        Intents = _creds.UsePrivilegedIntents ? intents ?? IntentState.All : IntentState.None;
        if (!_creds.UsePrivilegedIntents)
            Log.Warning("You are not using privileged intents. Some features will not work properly");
        else if (!Intents.IsAll)
            Log.Warning("Discord does not allow these privileged intents, so the bot connects without them: {Intents}",
                Intents.MissingNames());

        if (!Intents.MessageContent)
            Log.Information("Without Message Content, users run commands with a mention, for example @Bot help");

        var config = new DiscordSocketConfig
        {
            MessageCacheSize = messageCacheSize,
            LogLevel = LogSeverity.Warning,
            ConnectionTimeout = int.MaxValue,
            TotalShards = _creds.TotalShards,
            ShardId = shardId,
            AlwaysDownloadUsers = false,
            AlwaysResolveStickers = false,
            AlwaysDownloadDefaultStickers = false,
            GatewayIntents = Intents.GatewayIntents,
            LogGatewayIntentWarnings = false,
            FormatUsersInBidirectionalUnicode = false,
            DefaultRetryMode = RetryMode.Retry502,
#if GLOBAL_NADEKO
            IncludeRawPayloadOnGatewayErrors = true,
#endif
        };

        if (fluxer is not null)
            FluxerClient.Apply(config, fluxer, Links);

        Client = new(config);

        _commandService = new(new()
        {
            CaseSensitiveCommands = false,
            DefaultRunMode = RunMode.Sync,
        });

        // _interactionService = new(Client.Rest);

        Client.Log += Client_Log;
        if (exitsOnRefusedIntents)
            Client.Disconnected += OnDisconnected;

        _loadedAssemblies =
        [
            typeof(Bot).Assembly // bot
        ];
    }


    public IReadOnlyList<ulong> GetCurrentGuildIds()
        => Client.Guilds.Select(x => x.Id).ToList().AsReadOnly();

    private Task AddServices()
    {
        var startTime = Stopwatch.GetTimestamp();

        var svcs = new Container();

        svcs.AddSingleton<IBotCreds>(_ => _credsProvider.GetCreds());
        svcs.AddSingleton<DbService, DbService>(_db);
        svcs.AddSingleton<IBotCredsProvider>(_credsProvider);
        svcs.AddSingleton<DiscordSocketClient>(Client);
        svcs.AddSingleton<CommandService>(_commandService);
        svcs.AddSingleton<Bot>(this);
        svcs.AddSingleton<IBot>(this);
        svcs.AddSingleton(new BotPolicy(false));
        svcs.AddSingleton(Intents);
        svcs.AddSingleton(_shard);
        svcs.AddSingleton(Links);

        svcs.AddSingleton(_main?.Services.GetRequiredService<PlatformClients>() ?? new PlatformClients());

        svcs.AddSingleton<ISeria, JsonSeria>();
        svcs.AddSingleton<IConfigSeria, YamlSeria>();
        svcs.AddSingleton<IMemoryCache, MemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        svcs.AddSingleton<IBehaviorHandler, BehaviorHandler>();


        foreach (var a in _loadedAssemblies)
        {
            svcs.AddConfigServices(a)
                .AddLifetimeServices(a, _shard.IsFluxer);
        }

        svcs.AddMusic()
            .AddCache(_creds, _main?.Services)
            .AddHttpClients();

        if (!IsCoordinated)
        {
            svcs.AddSingleton<ICoordinator, SingleProcessCoordinator>();
        }
        else
        {
            RemoteHttpCoordinator.IgnoreHangup();
            svcs.AddSingleton<RemoteHttpCoordinator>();
            svcs.AddSingleton<ICoordinator>(_ => svcs.GetRequiredService<RemoteHttpCoordinator>());
            svcs.AddSingleton<IReadyExecutor>(_ => svcs.GetRequiredService<RemoteHttpCoordinator>());
        }

        _configureServices?.Invoke(svcs);

        svcs.AddSingleton<IServiceProvider>(svcs);

        //initialize Services
        Services = svcs;
        Services.GetRequiredService<IBehaviorHandler>().Initialize();

        foreach (var a in _loadedAssemblies)
        {
            LoadTypeReaders(a);
        }

        Log.Information("All services loaded in {ServiceLoadTime:F2}s",
            Stopwatch.GetElapsedTime(startTime).TotalSeconds);

        return Task.CompletedTask;
    }

    private void LoadTypeReaders(Assembly assembly)
    {
        var filteredTypes = assembly.GetExportedTypes()
            .Where(x => x.IsSubclassOf(typeof(TypeReader))
                        && x.BaseType?.GetGenericArguments().Length > 0
                        && !x.IsAbstract);

        foreach (var ft in filteredTypes)
        {
            var baseType = ft.BaseType;
            if (baseType is null)
                continue;

            var typeReader = (TypeReader)ActivatorUtilities.CreateInstance(Services, ft);
            var typeArgs = baseType.GetGenericArguments();
            _commandService.AddTypeReader(typeArgs[0], typeReader);
        }
    }

    // Returns false when this side stays off until the program starts again.
    private async Task<bool> LoginAsync(string token)
    {
        var clientReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task SetClientReady()
        {
            clientReady.TrySetResult(true);
            if (_shard.IsFluxer)
                return;

            try
            {
                foreach (var chan in await Client.GetDMChannelsAsync())
                    await chan.CloseAsync();
            }
            catch
            {
                // ignored
            }
        }

        // Discord.Net does not check the token at login. It connects again and again when the platform refuses it.
        var tokenRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = false;

        Task OnRefusedToken(Exception ex)
        {
            var fluxerStopped = _shard.IsFluxer && GatewayClose.CodeOf(ex) == FluxerSocket.STOP_CODE;
            if (reported || (!fluxerStopped && ex is not HttpException { HttpCode: HttpStatusCode.Unauthorized }))
                return Task.CompletedTask;

            reported = true;
            if (!fluxerStopped)
                LoginErrorHandler.Handle(ex, _shard.Platform);

            if (!_exitsOnFailure || fluxerStopped)
                tokenRefused.TrySetResult();

            return Task.CompletedTask;
        }

        //connect
        Log.Information("Shard {ShardId} logging in ...", Client.ShardId);
        Client.Ready += SetClientReady;
        Client.Disconnected += OnRefusedToken;
        for (var delay = _firstLoginDelay;; delay = NextLoginDelay(delay))
        {
            try
            {
                // Discord.Net knows only the format of a Discord token.
                await Client.LoginAsync(TokenType.Bot, token, validateToken: !_shard.IsFluxer);
                if (_fluxer is not null && !await IsKnownFluxerServerAsync())
                    return false;

                await Client.StartAsync();
                break;
            }
            catch (Exception ex)
            {
                LoginErrorHandler.Handle(ex, _shard.Platform);
                if (_exitsOnFailure)
                    Helpers.ReadErrorAndExit(ex is HttpException ? 101 : 5);

                if (ex is HttpException { HttpCode: HttpStatusCode.Unauthorized })
                {
                    LogStaysOff();
                    return false;
                }

                Log.Warning("The bot tries to log in to {Platform} again in {Delay}", _shard.Platform, delay);
                await Task.Delay(delay);
            }
        }

        var refused = await Task.WhenAny(clientReady.Task, tokenRefused.Task).ConfigureAwait(false) == tokenRefused.Task;
        Client.Ready -= SetClientReady;
        Client.Disconnected -= OnRefusedToken;
        if (refused)
        {
            await Client.StopAsync();
            if (_exitsOnFailure)
                Helpers.ReadErrorAndExit(101);

            LogStaysOff();
            return false;
        }

        Client.JoinedGuild += Client_JoinedGuild;
        Client.LeftGuild += Client_LeftGuild;

        // _ = Client.SetStatusAsync(UserStatus.Online);
        Log.Information("Shard {ShardId} logged in", Client.ShardId);
        return true;
    }

    private void LogStaysOff()
        => Log.Error("The bot stays off on {Platform} until you correct the token in creds.yml and restart it", _shard.Platform);

    private async Task<bool> IsKnownFluxerServerAsync()
    {
        var application = await Client.GetApplicationInfoAsync();
        if (await FluxerServers.FindConflictAsync(_db, _fluxer.WebApp, application.Id) is not { } known)
            return true;

        Log.Error("The database has the data of the Fluxer server {KnownServer}, but the server at fluxer.url in creds.yml is {NewServer}. "
                  + "The ids belong to other people there, so the bot stays off on Fluxer. "
                  + "Put the old address back, or use a new database",
            known,
            _fluxer.WebApp);
        await Client.LogoutAsync();
        if (_exitsOnFailure)
            Helpers.ReadErrorAndExit(5);

        return false;
    }

    private static readonly TimeSpan _firstLoginDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _maxLoginDelay = TimeSpan.FromMinutes(30);

    public static TimeSpan NextLoginDelay(TimeSpan delay)
        => delay * 2 < _maxLoginDelay ? delay * 2 : _maxLoginDelay;

    private Task Client_LeftGuild(SocketGuild arg)
    {
        Log.Information("Left server: {GuildName} [{GuildId}] [available: {GuildAvailable}]", arg?.Name, arg?.Id, (arg as IGuild)?.Available);
        return Task.CompletedTask;
    }

    private Task Client_JoinedGuild(SocketGuild arg)
    {
        Log.Information("Joined server: {GuildName} [{GuildId}]", arg.Name, arg.Id);
        return Task.CompletedTask;
    }

    public async Task RunAsync()
    {
        if (ShardId == 0 && _main is null)
            await _db.SetupAsync();

        if (_fluxer is not null)
        {
            // The database must be ready, and both sides write the same config files when they load.
            if (_main is not null)
                await _main._servicesLoaded.Task;

            await Links.LoadAsync(_db);
        }

        var startTime = Stopwatch.GetTimestamp();

        var loginTask = LoginAsync(_creds.Token);
        var servicesTask = Task.Run(async () =>
        {
            Log.Information("Shard {ShardId} loading services...", ShardId);
            await AddServices();

            foreach (var a in _loadedAssemblies)
            {
                await _commandService.AddModulesAsync(a, Services);
            }

            _servicesLoaded.TrySetResult();
        });

        try
        {
            // The login can try again without an end, and a failed load of the services must show before that.
            await await Task.WhenAny(loginTask, servicesTask);
            await Task.WhenAll(loginTask, servicesTask);
        }
        catch (Exception ex) when (_main is null)
        {
            Log.Error(ex, "Error during startup");
            Helpers.ReadErrorAndExit(103);
        }

        if (!await loginTask)
            return;

        Services.GetRequiredService<PlatformClients>().Set(_shard.Platform, Client);

        await using (var uow = _db.GetDbContext())
        {
            var bot = Client.CurrentUser;
            uow.EnsureUserCreated(bot.Id, bot.Username, bot.AvatarId);
        }

        Log.Information("Shard {ShardId} connected in {Elapsed:F2}s",
            Client.ShardId,
            Stopwatch.GetElapsedTime(startTime).TotalSeconds);

        var commandHandler = Services.GetRequiredService<CommandHandler>();

        await EnsureBotOwnershipAsync();

        await commandHandler.InitializeAsync();

        _ = Task.Run(ExecuteReadySubscriptions);

        await commandHandler.StartHandling();

        Log.Information("Shard {ShardId} ready", Client.ShardId);
    }

    private async ValueTask EnsureBotOwnershipAsync()
    {
        try
        {
            if (_creds.OwnerIds.Count != 0)
                return;

            Log.Information("Initializing Owner Id...");
            var info = await Client.GetApplicationInfoAsync();
            _credsProvider.ModifyCredsFile(x => x.OwnerIds = [info.Owner.Id]);
            _credsProvider.Reload();
        }
        catch (Exception ex)
        {
            Log.Warning("Getting application info failed: {ErrorMessage}", ex.Message);
        }
    }

    private Task ExecuteReadySubscriptions()
    {
        var readyExecutors = Services.GetServices<IReadyExecutor>();
        var tasks = readyExecutors.Select(async toExec =>
        {
            try
            {
                await toExec.OnReadyAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex,
                    "Failed running OnReadyAsync method on {Type} type: {Message}",
                    toExec.GetType().Name,
                    ex.Message);
            }
        });

        return tasks.WhenAll();
    }

    private Task Client_Log(LogMessage arg)
    {
        if (arg.Message?.Contains("unknown dispatch", StringComparison.InvariantCultureIgnoreCase) ?? false)
            return Task.CompletedTask;

        // Discord.Net throws this after it removed the private channel of a newly linked member (see FluxerEvents).
        if (_shard.IsFluxer
            && arg.Exception is NotImplementedException
            && arg.Message?.Contains("(CHANNEL_DELETE)", StringComparison.Ordinal) == true)
            return Task.CompletedTask;

        if (GatewayClose.CodeOf(arg.Exception) == SelfHostIntents.DISALLOWED_INTENTS_CLOSE_CODE)
        {
            Log.Error("""
                      Discord refused a privileged intent which the bot asked for (gateway close 4014).
                      To use all features, turn on the privileged intents:
                      1. Open https://discord.com/developers/applications/ and select your application.
                      2. Click Bot and turn on Presence Intent, Server Members Intent and Message Content Intent.
                      3. Save the changes and restart the bot.
                      A bot in 100 or more servers must apply to Discord for each intent.
                      """);
            return Task.CompletedTask;
        }

        if (arg.Exception is not null)
        {
            Log.Warning(arg.Exception, "{ErrorSource} | {ErrorMessage}", arg.Source, arg.Message);
#if GLOBAL_NADEKO
            if (arg.Exception.Data is { } data)
            {
                Log.Warning("Full error: {FullError}",
                    JsonSerializer.Serialize(arg.Exception.Data,
                        new JsonSerializerOptions()
                        {
                            WriteIndented = true
                        }));
            }
#endif
        }
        else
        {
            Log.Warning("{ErrorSource} | {ErrorMessage}", arg.Source, arg.Message);
        }

        return Task.CompletedTask;
    }

    // Discord refuses the same intents on each reconnect, and each try uses one of the bot's daily logins.
    private Task OnDisconnected(Exception ex)
    {
        if (GatewayClose.CodeOf(ex) != SelfHostIntents.DISALLOWED_INTENTS_CLOSE_CODE
            || Interlocked.Exchange(ref _refusedIntents, 1) == 1)
            return Task.CompletedTask;

        _ = Task.Run(ExitForRefusedIntentsInternalAsync);
        return Task.CompletedTask;
    }

    private async Task ExitForRefusedIntentsInternalAsync()
    {
        try
        {
            await Client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The gateway did not close cleanly");
        }

        if (!_exitsOnFailure)
        {
            Log.Error("The bot stays off on Discord until you correct the intents and restart it. It continues on Fluxer");
            return;
        }

        var flags = await SelfHostIntents.ReadAsync(_creds.Token);
        if (flags is not null && flags.LacksAnyOf(Intents))
        {
            Log.Error("Discord does not allow these privileged intents now: {Intents}. "
                      + "Turn them on in the Developer Portal, or start the bot again to run without them",
                flags.MissingNames());
        }

        if (!SelfHostIntents.ExitsAtOnce(Intents, _startKnewFlags, flags))
        {
            Log.Error("The bot exits in {Delay}. Then start it again", SelfHostIntents.RetryDelay);
            await Task.Delay(SelfHostIntents.RetryDelay);
        }

        Helpers.ReadErrorAndExit(SelfHostIntents.EXIT_DISALLOWED_INTENTS);
    }

    public async Task RunAndBlockAsync()
    {
        await RunAsync();
        await Task.Delay(-1);
    }

    // `NadekoBot --commandlist <path>`: loads the services and modules as startup does, without a Discord
    // login or medusae, and writes data/commandlist.json to <path>. Services read their config files and
    // the database when they are created, so this runs in an empty temporary folder with a new database
    // and a placeholder token which is never used. `bot_*` environment variables would override those
    // creds (and could point the setup at a real database), so this mode ignores them.
    public static async Task WriteCommandListAsync(string path)
    {
        var fullPath = Path.GetFullPath(path);
        foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>())
        {
            if (key.StartsWith("bot_", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(key, null);
        }

        var originalDir = Directory.GetCurrentDirectory();
        var workDir = Directory.CreateTempSubdirectory("nadeko-commandlist-");
        try
        {
            Directory.SetCurrentDirectory(workDir.FullName);
            Directory.CreateDirectory("data");
            // The database setup reads the sql migrations from the working directory.
            var migrations = Path.Combine(AppContext.BaseDirectory, Db.DbMigrator.MIGRATIONS_DIR);
            Directory.CreateDirectory(Db.DbMigrator.MIGRATIONS_DIR);
            foreach (var file in Directory.GetFiles(migrations))
                File.Copy(file, Path.Combine(Db.DbMigrator.MIGRATIONS_DIR, Path.GetFileName(file)));
            await File.WriteAllTextAsync(BotCredsProvider.CREDS_FILE_NAME, "token: commandlist-only\ntotalShards: 1\n");

            var bot = new Bot(0, 1);
            await bot._db.SetupAsync();
            await bot.AddServices();
            foreach (var a in bot._loadedAssemblies)
                await bot._commandService.AddModulesAsync(a, bot.Services);

            // The repo file is what nadeko.bot shows for the public bot, so it always includes patron requirements.
            await bot.Services.GetRequiredService<Modules.Help.CommandListGenerator>().WriteCommandListFileAsync(fullPath, true);
            Log.Information("Wrote {Count} commands to {Path}", bot._commandService.Commands.Count(), fullPath);
        }
        finally
        {
            // Windows does not delete the current directory of a process.
            Directory.SetCurrentDirectory(originalDir);
            try
            {
                workDir.Delete(true);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not delete {Dir}", workDir.FullName);
            }
        }
    }
}