using Microsoft.Extensions.DependencyInjection;

namespace NadekoBot.Common;

/// <summary>
/// A command or a service which needs something that Fluxer does not have. On Fluxer the bot refuses the command
/// and leaves it out of the help. A service still exists there, because modules need it, but it does no work.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class DiscordOnlyAttribute : PreconditionAttribute
{
    public const string REASON = "This command does not work on Fluxer.";

    public override Task<PreconditionResult> CheckPermissionsAsync(
        ICommandContext context,
        CommandInfo command,
        IServiceProvider services)
        => Task.FromResult(services.GetRequiredService<ShardData>().IsFluxer
            ? PreconditionResult.FromError(REASON)
            : PreconditionResult.FromSuccess());

    // Discord.Net checks the marker of each parent module too.
    public static bool IsMarked(CommandInfo cmd)
    {
        if (cmd.Preconditions.Any(static x => x is DiscordOnlyAttribute))
            return true;

        for (var module = cmd.Module; module is not null; module = module.Parent)
        {
            if (module.Preconditions.Any(static x => x is DiscordOnlyAttribute))
                return true;
        }

        return false;
    }
}
