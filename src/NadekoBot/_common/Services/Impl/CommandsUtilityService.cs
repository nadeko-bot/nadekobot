using CommandLine;
using Nadeko.Common.Medusa;
using NadekoBot.Modules.Patronage;

namespace NadekoBot.Common;

public sealed class CommandsUtilityService : ICommandsUtilityService, INService
{
    private readonly CommandHandler _ch;
    private readonly IBotStrings _strings;
    private readonly DiscordPermOverrideService _dpos;
    private readonly IMessageSenderService _sender;
    private readonly ILocalization _loc;
    private readonly IMedusaLoaderService _medusae;
    private readonly IPatronageService _patronage;

    public CommandsUtilityService(
        CommandHandler ch,
        IBotStrings strings,
        DiscordPermOverrideService dpos,
        IMessageSenderService sender,
        ILocalization loc,
        IMedusaLoaderService medusae,
        IPatronageService patronage)
    {
        _ch = ch;
        _strings = strings;
        _dpos = dpos;
        _sender = sender;
        _loc = loc;
        _medusae = medusae;
        _patronage = patronage;
    }

    public EmbedBuilder GetCommandHelp(CommandInfo com, IGuild guild)
    {
        var prefix = _ch.GetPrefix(guild);

        var str = $"**`{prefix + com.Aliases.First()}`**";
        var alias = com.Aliases.Skip(1).FirstOrDefault();
        if (alias is not null)
            str += $" **| `{prefix + alias}`**";

        var culture = _loc.GetCultureInfo(guild);

        var em = _sender.CreateEmbed(guild?.Id)
                        .AddField(str, $"{com.RealSummary(_strings, _medusae, culture, prefix)}", true);

        _dpos.TryGetOverrides(guild?.Id ?? 0, com.PermKey(), out var overrides);
        var reqs = GetCommandRequirements(com, _patronage.IsEnabled, (GuildPermission?)overrides);
        if (reqs.Any())
            em.AddField(GetText(strs.requires, guild), string.Join("\n", reqs));

        var paramList = _strings.GetCommandStrings(com.Name, culture)?.Params;
        em
            .WithOkColor()
            .AddField(_strings.GetText(strs.usage),
                string.Join("\n", com.RealRemarksArr(_strings, _medusae, culture, prefix).Map(arg => Format.Code(arg))))
            .WithFooter(GetText(strs.module(com.Module.GetTopLevelModule().Name), guild));

        if (paramList is not null and not [])
        {
            var pl = paramList
                     .Select(x => Format.Code($"{prefix}{com.Name} {x.Keys.Select(y => $"<{y}>").Join(' ')}"))
                     .Distinct()
                     .Join('\n');

            em.AddField(GetText(strs.overloads, guild), pl);
        }

        var opt = GetNadekoOptionType(com.Attributes);
        if (opt is not null)
        {
            var hs = GetCommandOptionHelp(opt);
            if (!string.IsNullOrWhiteSpace(hs))
                em.AddField(GetText(strs.options, guild), hs);
        }

        return em;
    }

    public static string GetCommandOptionHelp(Type opt)
    {
        var strs = GetCommandOptionHelpList(opt);

        return string.Join("\n", strs);
    }

    public static List<string> GetCommandOptionHelpList(Type opt)
    {
        var strs = opt.GetProperties()
                      .Select(x => x.GetCustomAttributes(true).FirstOrDefault(a => a is OptionAttribute))
                      .Where(x => x is not null)
                      .Cast<OptionAttribute>()
                      .Select(x =>
                      {
                          var toReturn = $"`--{x.LongName}`";

                          if (!string.IsNullOrWhiteSpace(x.ShortName))
                              toReturn += $" (`-{x.ShortName}`)";

                          toReturn += $"   {x.HelpText}  ";
                          return toReturn;
                      })
                      .ToList();

        return strs;
    }

    public static Type? GetNadekoOptionType(IEnumerable<Attribute> attributes)
        => attributes
           .Select(a => a.GetType())
           .Where(a => a.IsGenericType
                       && a.GetGenericTypeDefinition() == typeof(NadekoOptionsAttribute<>))
           .Select(a => a.GenericTypeArguments[0])
           .FirstOrDefault();

    private const string USER_PERM_PREFIX = "User: ";
    private const string BOT_PERM_PREFIX = "Bot: ";

    // Discord.Net checks the preconditions of the command and of its groups, so the list must too.
    // ModuleInfo.Preconditions already holds the preconditions of the parent groups.
    private static IEnumerable<PreconditionAttribute> GetPreconditionsInternal(CommandInfo cmd)
        => cmd.Preconditions.Concat(cmd.Module.Preconditions);

    private static bool HasPreconditionInternal<T>(CommandInfo cmd)
        where T : PreconditionAttribute
    {
        foreach (var p in GetPreconditionsInternal(cmd))
        {
            if (p is T)
                return true;
        }

        return false;
    }

    public static string[] GetCommandRequirements(CommandInfo cmd, bool patronageEnabled, GuildPerm? overrides = null)
    {
        var toReturn = new List<string>();

        if (HasPreconditionInternal<OwnerOnlyAttribute>(cmd))
            toReturn.Add("Bot Owner Only");

        if (HasPreconditionInternal<BotProfilePermAttribute>(cmd))
            toReturn.Add(BotProfilePermAttribute.REQUIREMENT);

        // PatronOnlyAttribute lets everyone through when the patron system is off.
        var patronAttr = patronageEnabled
            ? GetPreconditionsInternal(cmd)
              .OfType<PatronOnlyAttribute>()
              .FirstOrDefault()
            : null;

        if (patronAttr is not null)
        {
            if (patronAttr.MinTier != PatronTier.None)
                toReturn.Add($"Patron Tier {patronAttr.MinTier}+");
            else
                toReturn.Add("Patron Only");
        }

        if (HasPreconditionInternal<NoPublicBotAttribute>(cmd))
            toReturn.Add("No Public Bot");

        if (HasPreconditionInternal<NoAiAgentAttribute>(cmd))
            toReturn.Add(NoAiAgentAttribute.REQUIREMENT);

        if (HasPreconditionInternal<OnlyPublicBotAttribute>(cmd))
            toReturn.Add("Only Public Bot");

        var userReqs = new List<string>();
        var botReqs = new List<string>();
        foreach (var p in GetPreconditionsInternal(cmd))
        {
            if (p is RequireUserPermissionAttribute userPerm
                && GetPermissionStringInternal(userPerm.GuildPermission, userPerm.ChannelPermission) is { } userStr)
            {
                var line = USER_PERM_PREFIX + userStr;

                // an override bypasses UserPerm and the server part of BotProfilePerm, the plain Discord.Net attribute still applies
                if (overrides is not null && p is UserPermAttribute)
                    line = Format.Strikethrough(line);

                // the same permission can be on the method and on its group
                if (!userReqs.Contains(line))
                    userReqs.Add(line);
            }
            else if (p is RequireBotPermissionAttribute botPerm
                     && GetPermissionStringInternal(botPerm.GuildPermission, botPerm.ChannelPermission) is { } botStr)
            {
                var line = BOT_PERM_PREFIX + botStr;
                if (!botReqs.Contains(line))
                    botReqs.Add(line);
            }
        }

        if (overrides is not null)
        {
            var line = USER_PERM_PREFIX + GetPreconditionString(overrides.Value);
            if (!userReqs.Contains(line))
                userReqs.Add(line);
        }

        toReturn.AddRange(userReqs);
        toReturn.AddRange(botReqs);

        return toReturn.ToArray();
    }

    private static string? GetPermissionStringInternal(GuildPerm? guildPerm, ChannelPerm? channelPerm)
    {
        if (channelPerm is { } cPerm)
            return GetPreconditionString(cPerm);

        if (guildPerm is { } gPerm)
            return GetPreconditionString(gPerm);

        return null;
    }

    public static string GetPreconditionString(ChannelPerm perm)
        => (perm + " Channel Permission").Replace("Guild", "Server");

    public static string GetPreconditionString(GuildPerm perm)
        => (perm + " Server Permission").Replace("Guild", "Server");

    public string GetText(LocStr str, IGuild? guild)
        => _strings.GetText(str, guild?.Id);
}

public interface ICommandsUtilityService
{
    EmbedBuilder GetCommandHelp(CommandInfo com, IGuild guild);
}