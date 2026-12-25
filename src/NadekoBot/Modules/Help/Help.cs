#nullable disable
using NadekoBot.Modules.Help.Common;
using NadekoBot.Modules.Help.Services;
using NadekoBot.Modules.Patronage;
using Nadeko.Common.Medusa;

namespace NadekoBot.Modules.Help;

public sealed partial class Help : NadekoModule<HelpService>
{
    public const string PATREON_URL = "https://patreon.com/nadekobot";

    // Discord allows at most 25 options per select menu and 25 fields per embed.
    private const int SELECT_MENU_PAGE_SIZE = 15;

    private readonly ICommandsUtilityService _cus;
    private readonly CommandService _cmds;
    private readonly IPermissionChecker _perms;
    private readonly IServiceProvider _services;
    private readonly DiscordSocketClient _client;
    private readonly IBotStrings _strings;

    private readonly AsyncLazy<ulong> _lazyClientId;
    private readonly IMedusaLoaderService _medusae;
    private readonly CommandListGenerator _cmdListGen;
    private readonly IPatronageService _patronage;
    private readonly ShardData _shardData;

    public Help(
        ICommandsUtilityService _cus,
        IPermissionChecker perms,
        CommandService cmds,
        IServiceProvider services,
        DiscordSocketClient client,
        IBotStrings strings,
        IMedusaLoaderService medusae,
        CommandListGenerator cmdListGen,
        IPatronageService patronage,
        ShardData shardData)
    {
        _shardData = shardData;
        this._cus = _cus;
        _cmds = cmds;
        _perms = perms;
        _services = services;
        _client = client;
        _strings = strings;
        _medusae = medusae;
        _cmdListGen = cmdListGen;
        _patronage = patronage;

        _lazyClientId = new(async () => (await _client.GetApplicationInfoAsync()).Id);
    }

    public async Task<SmartText> GetHelpString()
        => await _service.GetHelpTextAsync(new ReplacementContext(Context), await _lazyClientId.Value, prefix);

    [Cmd]
    public async Task Modules(int page = 1)
    {
        if (--page < 0)
            return;

        var withCommands = _cmds.Commands.Where(CanWorkHere).Select(static x => x.Module.GetTopLevelModule()).ToHashSet();
        var topLevelModules = new List<ModuleInfo>();
        foreach (var m in _cmds.Modules.GroupBy(x => x.GetTopLevelModule()).OrderBy(x => x.Key.Name).Select(x => x.Key))
        {
            if (!withCommands.Contains(m))
                continue;

            var result = await _perms.CheckPermsAsync(ctx.Guild,
                ctx.Channel,
                ctx.User,
                m.Name,
                null);

#if GLOBAL_NADEKO
            if (m.Preconditions.Any(x => x is NoPublicBotAttribute))
                continue;
#endif

            if (result.IsAllowed)
                topLevelModules.Add(m);
        }

        NadekoInteractionBase inter = null;
        if (topLevelModules.Count <= 25)
        {
            var menu = new SelectMenuBuilder()
                .WithPlaceholder("Select a module to see its commands")
                .WithCustomId("cmds:modules_select");

            foreach (var m in topLevelModules)
                menu.AddOption(m.Name, m.Name, GetModuleEmoji(m.Name));

            inter = _inter.Create(ctx.User.Id,
                menu,
                async (smc) =>
                {
                    await smc.DeferAsync();
                    var val = smc.Data.Values.FirstOrDefault();
                    if (val is null)
                        return;

                    await Commands(val);
                });
        }

        var paginated = Response()
            .Paginated()
            .Items(topLevelModules)
            .PageSize(12)
            .CurrentPage(page)
            .AddFooter(false)
            .Page((items, _) =>
            {
                var embed = CreateEmbed().WithOkColor().WithTitle(GetText(strs.list_of_modules));

                if (!items.Any())
                {
                    embed = embed.WithOkColor().WithDescription(GetText(strs.module_page_empty));
                    return embed;
                }

                items
                    .ToList()
                    .ForEach(module => embed.AddField($"{GetModuleEmoji(module.Name)} {module.Name}",
                        GetModuleDescription(module.Name)
                        + "\n"
                        + Format.Code(GetText(strs.module_footer(prefix, module.Name.ToLowerInvariant()))),
                        true));

                return embed;
            });

        if (inter is not null)
            paginated.Interaction(inter);

        await paginated.SendAsync();
    }

    private bool CanWorkHere(CommandInfo cmd)
        => !_shardData.IsFluxer || !DiscordOnlyAttribute.IsMarked(cmd);

    private string GetModuleDescription(string moduleName)
    {
        var key = GetModuleLocStr(moduleName);

        if (key.Key == strs.module_description_missing.Key)
        {
            var desc = _medusae
                .GetLoadedMedusae(Culture)
                .FirstOrDefault(m => m.Sneks
                    .Any(x => x.Name.Equals(moduleName,
                        StringComparison.InvariantCultureIgnoreCase)))
                ?.Description;

            if (desc is not null)
                return desc;
        }

        return GetText(key);
    }

    private LocStr GetModuleLocStr(string moduleName)
    {
        switch (moduleName.ToLowerInvariant())
        {
            case "help":
                return strs.module_description_help;
            case "administration":
                return strs.module_description_administration;
            case "expressions":
                return strs.module_description_expressions;
            case "searches":
                return strs.module_description_searches;
            case "utility":
                return strs.module_description_utility;
            case "games":
                return strs.module_description_games;
            case "gambling":
                return strs.module_description_gambling;
            case "music":
                return strs.module_description_music;
            case "permissions":
                return strs.module_description_permissions;
            case "xp":
                return strs.module_description_xp;
            case "medusa":
                return strs.module_description_medusa;
            case "patronage":
                return strs.module_description_patronage;
            case "owner":
                return strs.module_description_owner;
            case "waifus":
                return strs.module_description_waifus;
            default:
                return strs.module_description_missing;
        }
    }

    private string GetModuleEmoji(string moduleName)
    {
        moduleName = moduleName.ToLowerInvariant();
        switch (moduleName)
        {
            case "help":
                return "❓";
            case "administration":
                return "🛠️";
            case "expressions":
                return "🗣️";
            case "searches":
                return "🔍";
            case "utility":
                return "🔧";
            case "games":
                return "🎲";
            case "gambling":
                return "💰";
            case "music":
                return "🎶";
            case "permissions":
                return "🚓";
            case "xp":
                return "📝";
            case "patronage":
                return "💝";
            case "owner":
                return "👑";
            case "waifus":
                return "🎀";
            default:
                return "📖";
        }
    }

    [Cmd]
    [NadekoOptions<CommandsOptions>]
    public async Task Commands(string module = null, params string[] args)
    {
        if (string.IsNullOrWhiteSpace(module))
        {
            await Modules();
            return;
        }

        var (opts, _) = OptionsParser.ParseFrom(new CommandsOptions(), args);

        // Find commands for that module
        // don't show commands which are blocked
        // order by name
        var allowed = new List<CommandInfo>();

        var mdls = _cmds.Commands
            .Where(c => c.Module.GetTopLevelModule()
                .Name
                .StartsWith(module, StringComparison.InvariantCultureIgnoreCase))
            .Where(CanWorkHere)
            .ToArray();

        if (mdls.Length == 0)
        {
            var group = _cmds.Modules
                .Where(x => x.Parent is not null)
                .FirstOrDefault(x => string.Equals(x.Name.Replace("Commands", ""),
                    module,
                    StringComparison.InvariantCultureIgnoreCase));

            if (group is not null)
            {
                await Group(group);
                return;
            }
        }

        foreach (var cmd in mdls)
        {
            var result = await _perms.CheckPermsAsync(ctx.Guild,
                ctx.Channel,
                ctx.User,
                cmd.Module.GetTopLevelModule().Name,
                cmd.Name,
                checkCooldown: false);

            if (result.IsAllowed)
                allowed.Add(cmd);
        }


        var cmds = allowed.OrderBy(c => c.Aliases[0])
            .DistinctBy(x => x.Aliases[0])
            .ToList();


        // check preconditions for all commands, but only if it's not 'all'
        // because all will show all commands anyway, no need to check
        var succ = new HashSet<CommandInfo>();
        if (opts.View != CommandsOptions.ViewType.All)
        {
            succ =
            [
                ..(await cmds.Select(async x =>
                    {
                        var pre = await x.CheckPreconditionsAsync(Context, _services);
                        return (Cmd: x, Succ: pre.IsSuccess);
                    })
                    .WhenAll()).Where(x => x.Succ)
                .Select(x => x.Cmd)
            ];

            if (opts.View == CommandsOptions.ViewType.Hide)
                // if hidden is specified, completely remove these commands from the list
                cmds = cmds.Where(x => succ.Contains(x)).ToList();
        }

        var cmdsWithGroup = cmds.GroupBy(c => c.Module.GetGroupName())
            .OrderBy(x => x.Key == x.First().Module.Name ? int.MaxValue : x.Count())
            .ToList();

        if (cmdsWithGroup.Count == 0)
        {
            if (opts.View != CommandsOptions.ViewType.Hide)
                await Response().Error(strs.module_not_found).SendAsync();
            else
                await Response().Error(strs.module_not_found_or_cant_exec).SendAsync();
            return;
        }

        if (cmdsWithGroup.Count == 1)
        {
            var singleModule = _cmds.Modules.FirstOrDefault(x
                => string.Equals(x.Name.Replace("Commands", ""),
                    cmdsWithGroup[0].Key,
                    StringComparison.InvariantCultureIgnoreCase));

            if (singleModule is not null)
            {
                await Group(singleModule);
                return;
            }
        }

        var groups = cmdsWithGroup.ToArray();

        await Response()
            .Paginated()
            .Items(groups)
            .PageSize(SELECT_MENU_PAGE_SIZE)
            .AddFooter(false)
            .Interaction(page => Task.FromResult(
                CreateGroupSelect(groups.Skip(page * SELECT_MENU_PAGE_SIZE).Take(SELECT_MENU_PAGE_SIZE))))
            .Page((items, _) =>
            {
                var embed = CreateEmbed().WithOkColor();

                foreach (var g in items)
                {
                    var transformed = g
                        .Select(x =>
                        {
                            var prepend = string.Empty;

                            var isOwnerOnly = x.Preconditions.Any(x => x is OwnerOnlyAttribute);
                            if (isOwnerOnly)
                                prepend = " \\👑";

                            // PatronOnlyAttribute lets everyone through when the patron system is off.
                            var isPatronOnly = _patronage.IsEnabled
                                && (x.Preconditions.Any(static p => p is PatronOnlyAttribute)
                                    || x.Module.Preconditions.Any(static p => p is PatronOnlyAttribute)
                                    || x.Module.GetTopLevelModule()
                                        .Preconditions.Any(static p => p is PatronOnlyAttribute));
                            if (isPatronOnly)
                                prepend += " \\❤️";

                            //if cross is specified, and the command doesn't satisfy the requirements, cross it out
                            if (opts.View == CommandsOptions.ViewType.Cross)
                            {
                                var outp = $"{(succ.Contains(x) ? "✅" : "❌")} {prefix + x.Aliases[0]}";

                                return prepend + outp;
                            }

                            var output = prefix + x.Aliases[0];

                            if (x.Aliases.Count > 1)
                                output += " | " + prefix + x.Aliases[1];

                            if (opts.View == CommandsOptions.ViewType.All)
                                return prepend + output;

                            return output;
                        });

                    embed.AddField(g.Key, "" + string.Join("\n", transformed) + "", true);
                }

                return embed.WithFooter(GetText(strs.commands_instr(prefix)));
            })
            .SendAsync();
    }

    private NadekoInteractionBase CreateGroupSelect(IEnumerable<IGrouping<string, CommandInfo>> groups)
    {
        var sb = new SelectMenuBuilder()
            .WithCustomId("cmds:submodule_select")
            .WithPlaceholder("Select a submodule to see detailed commands");

        foreach (var g in groups)
            sb.AddOption(g.Key, g.Key);

        return _inter.Create(ctx.User.Id,
            sb,
            async (smc) =>
            {
                var groupName = smc.Data.Values.FirstOrDefault();
                var mdl = _cmds.Modules.FirstOrDefault(x
                    => string.Equals(x.Name.Replace("Commands", ""),
                        groupName,
                        StringComparison.InvariantCultureIgnoreCase));
                await smc.DeferAsync();
                await Group(mdl);
            }
        );
    }

    private async Task Group(ModuleInfo group)
    {
        var cmds = group.Commands.Where(CanWorkHere).DistinctBy(x => x.Aliases[0]).ToArray();
        if (cmds.Length == 0)
        {
            await Response().Error(strs.module_not_found).SendAsync();
            return;
        }

        await Response()
            .Paginated()
            .Items(cmds)
            .PageSize(SELECT_MENU_PAGE_SIZE)
            .Interaction(page => Task.FromResult(
                CreateCommandSelect(cmds.Skip(page * SELECT_MENU_PAGE_SIZE).Take(SELECT_MENU_PAGE_SIZE))))
            .Page((items, _) =>
            {
                var eb = CreateEmbed()
                    .WithTitle(GetText(strs.cmd_group_commands(group.Name)))
                    .WithOkColor();

                foreach (var cmd in items)
                {
                    string cmdName;
                    if (cmd.Aliases.Count > 1)
                        cmdName = Format.Code(prefix + cmd.Aliases[0]) + " | " + Format.Code(prefix + cmd.Aliases[1]);
                    else
                        cmdName = Format.Code(prefix + cmd.Aliases.First());

                    eb.AddField(cmdName, cmd.RealSummary(_strings, _medusae, Culture, prefix));
                }

                return eb;
            })
            .SendAsync();
    }

    private NadekoInteractionBase CreateCommandSelect(IEnumerable<CommandInfo> cmds)
    {
        var menu = new SelectMenuBuilder()
            .WithCustomId("cmds:group_select")
            .WithPlaceholder("Select a command to see its details");

        foreach (var cmd in cmds)
            menu.AddOption(prefix + cmd.Aliases[0], cmd.Aliases[0]);

        return _inter.Create(ctx.User.Id,
            menu,
            async (smc) =>
            {
                await smc.DeferAsync();

                await H(smc.Data.Values.FirstOrDefault());
            });
    }

    [Cmd]
    [Priority(0)]
    public async Task H([Leftover] string fail)
    {
        var prefixless =
            _cmds.Commands.FirstOrDefault(x =>
                x.Aliases.Any(cmdName => cmdName.Equals(fail, StringComparison.InvariantCultureIgnoreCase)));
        if (prefixless is not null)
        {
            await H(prefixless);
            return;
        }

        if (fail.StartsWith(prefix))
            fail = fail[prefix.Length..];

        var group = _cmds.Modules
            .SelectMany(x => x.Submodules)
            .FirstOrDefault(x => string.Equals(x.Group,
                fail,
                StringComparison.InvariantCultureIgnoreCase));

        if (group is not null)
        {
            await Group(group);
            return;
        }

        await Response().Error(strs.command_not_found).SendAsync();
    }

    [Cmd]
    [Priority(1)]
    public async Task H([Leftover] CommandInfo com = null)
    {
        var channel = ctx.Channel;
        if (com is null)
        {
            try
            {
                var ch = channel is ITextChannel ? await ctx.User.CreateDMChannelAsync() : channel;
                var data = await GetHelpString();
                if (data == default)
                    return;

                await Response().Channel(ch).Text(data).SendAsync();
                try
                {
                    await ctx.OkAsync();
                }
                catch
                {
                } // ignore if bot can't react
            }
            catch (Exception)
            {
                await Response().Error(strs.cant_dm).SendAsync();
            }

            return;
        }

        if (!CanWorkHere(com))
        {
            await Response().Error(strs.discord_only).SendAsync();
            return;
        }

        var embed = _cus.GetCommandHelp(com, ctx.Guild);
        await _sender.Response(channel).Embed(embed).SendAsync();
    }

    [Cmd]
    [OwnerOnly]
    public async Task GenCmdList()
    {
        _ = ctx.Channel.TriggerTypingAsync();

        await using var rDataStream = _cmdListGen.GenerateCommandListStream(prefix, Culture);
        await ctx.Channel.SendFileAsync(rDataStream, "cmds.json", GetText(strs.commandlist_regen));
    }

    [Cmd]
    public async Task Guide()
        => await Response()
            .Confirm(strs.guide("https://nadeko.bot/commands",
                "https://docs.nadeko.bot/"))
            .SendAsync();

    [Cmd]
    [DiscordOnly]
    [OnlyPublicBot]
    public async Task Donate()
    {
        var eb = CreateEmbed()
            .WithOkColor()
            .WithTitle("Thank you for considering to donate to the NadekoBot project!");

        eb
            .WithDescription("""
                             NadekoBot relies on donations to keep the servers, services and APIs running.
                             Donating will give you access to some exclusive features. You can read about them on the [patreon page](https://patreon.com/join/nadekobot)
                             """)
            .AddField("Donation Instructions",
                $"""
                 🗒️ Before pledging it is recommended to open your DMs as Nadeko will send you a welcome message with instructions after you pledge has been processed and confirmed.

                 **Step 1:** ❤️ Pledge on Patreon ❤️

                 `1.` Go to <https://patreon.com/join/nadekobot> and choose a tier.
                 `2.` Make sure your payment is processed and accepted.

                 **Step 2** 🤝 Connect your Discord account 🤝

                 `1.` Go to your profile settings on Patreon and connect your Discord account to it.
                 *please make sure you're logged into the correct Discord account*

                 If you do not know how to do it, you may [follow instructions here](https://support.patreon.com/hc/en-us/articles/212052266-How-do-I-connect-Discord-to-Patreon-Patron-)

                 **Step 3** ⏰ Wait a short while (usually 1-3 minutes) ⏰
                   
                 Nadeko will DM you the welcome instructions, and you will receive your rewards!
                 🎉 **Enjoy!** 🎉
                 """);

        try
        {
            await Response()
                .Channel(await ctx.User.CreateDMChannelAsync())
                .Embed(eb)
                .SendAsync();

            _ = ctx.OkAsync();
        }
        catch
        {
            await Response().Error(strs.cant_dm).SendAsync();
        }
    }
}