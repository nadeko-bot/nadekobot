using System.Collections.Frozen;

namespace NadekoBot.Common.Fluxer;

/// <summary>Marks the commands which need a bot on both platforms.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class BothPlatformsAttribute : Attribute;

/// <summary>The commands which cannot work in this bot. The help, the lists and the command search leave them out.</summary>
public sealed class HiddenCommands(IBotCreds creds, PlatformClients clients, CommandService commands) : INService
{
    /// <summary>Returns null for a command which works here.</summary>
    public LocStr? GetReason(CommandInfo cmd)
    {
        if (creds.IsFluxer() && DiscordOnlyAttribute.IsMarked(cmd))
            return strs.discord_only;

        if (!clients.ExpectsBoth && cmd.Module.Attributes.Any(static x => x is BothPlatformsAttribute))
            return strs.link_one_platform;

        return null;
    }

    public bool IsHidden(CommandInfo cmd)
        => GetReason(cmd) is not null;

    /// <summary>True for a module which has commands, and all of them are hidden.</summary>
    public bool IsHidden(ModuleInfo topLevelModule)
    {
        var found = false;
        foreach (var cmd in commands.Commands)
        {
            if (cmd.Module.GetTopLevelModule() != topLevelModule)
                continue;

            if (!IsHidden(cmd))
                return false;

            found = true;
        }

        return found;
    }

    /// <summary>The names of the commands which have no form that works here.</summary>
    public FrozenSet<string> GetNames()
        => commands.Commands
            .GroupBy(static x => x.Aliases[0], StringComparer.OrdinalIgnoreCase)
            .Where(x => x.All(IsHidden))
            .Select(static x => x.Key)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
