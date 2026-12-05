#nullable disable
namespace NadekoBot.Db.Models;

public class Warning : DbEntity
{
    public ulong GuildId { get; set; }
    public ulong UserId { get; set; }
    public string Reason { get; set; }
    public bool Forgiven { get; set; }
    public string ForgivenBy { get; set; }
    public string Moderator { get; set; }
    public long Weight { get; set; }

    // a kick, ban or softban note has weight 0, so it never counts toward .warnpunish
    public WarningKind Kind { get; set; }
}

public enum WarningKind
{
    Warning = 0,
    Kick = 1,
    Ban = 2,
    Softban = 3,
}

public static class WarningKindExtensions
{
    // lowercase names for the API and the AI agent
    public static string ToKey(this WarningKind kind)
        => kind switch
        {
            WarningKind.Kick => "kick",
            WarningKind.Ban => "ban",
            WarningKind.Softban => "softban",
            _ => "warning"
        };
}
