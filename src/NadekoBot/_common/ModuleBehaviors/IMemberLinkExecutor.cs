namespace NadekoBot.Common.ModuleBehaviors;

/// <summary>
/// A service which keeps member ids in memory. The database already has the Discord id in each row.
/// </summary>
public interface IMemberLinkExecutor
{
    Task OnMemberLinkedAsync(ulong fluxerId, ulong discordId);
}
