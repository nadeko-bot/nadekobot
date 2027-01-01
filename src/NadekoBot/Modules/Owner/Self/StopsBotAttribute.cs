namespace NadekoBot.Modules.Owner.Services;

// Marks a command which stops or restarts the process or a shard. As a startup or auto command it would do so in a loop.
[AttributeUsage(AttributeTargets.Method)]
public sealed class StopsBotAttribute : Attribute
{
    // Resolves a text like CommandHandler.TryRunCommand, but without the input transformers: OwnerOnly refuses their output.
    public static string? FindCommand(CommandService cmds, string prefix, ulong botId, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // The bot sends the text to the channel first, and Discord trims a message.
        var content = text.Trim();

        // Checked with every intent, because Discord can take Message Content away after the save.
        if (MentionPrefix.TryStrip(content, botId, prefix, out var mentioned))
            content = mentioned;

        if (!content.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var result = cmds.Search(content[prefix.Length..]);
        if (!result.IsSuccess)
            return null;

        foreach (var match in result.Commands)
        {
            foreach (var attr in match.Command.Attributes)
            {
                if (attr is StopsBotAttribute)
                    return match.Command.Name;
            }
        }

        return null;
    }
}
