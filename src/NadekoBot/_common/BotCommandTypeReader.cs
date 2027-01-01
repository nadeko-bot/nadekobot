#nullable disable
using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace NadekoBot.Common.TypeReaders;

public sealed class CommandTypeReader : NadekoTypeReader<CommandInfo>
{
    // Each platform has its own commands.
    private static readonly ConditionalWeakTable<CommandService, FrozenDictionary<string, CommandInfo>> _lookups = [];

    private readonly CommandService _cmds;
    private readonly ICommandHandler _handler;

    public CommandTypeReader(ICommandHandler handler, CommandService cmds)
    {
        _handler = handler;
        _cmds = cmds;
    }

    // Medusa adds and removes modules at runtime, and CommandService raises no event for it.
    public static void Invalidate()
        => _lookups.Clear();

    public override ValueTask<TypeReaderResult<CommandInfo>> ReadAsync(ICommandContext ctx, string input)
    {
        var prefix = _handler.GetPrefix(ctx.Guild);
        if (!input.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase))
            return new(TypeReaderResult.FromError<CommandInfo>(CommandError.ParseFailed, "No such command found."));

        input = input[prefix.Length..];

        var lookup = _lookups.TryGetValue(_cmds, out var known) ? known : Rebuild();

        if (!lookup.TryGetValue(input, out var cmd))
            return new(TypeReaderResult.FromError<CommandInfo>(CommandError.ParseFailed, "No such command found."));

        return new(TypeReaderResult.FromSuccess(cmd));
    }

    private FrozenDictionary<string, CommandInfo> Rebuild()
    {
        var builder = new Dictionary<string, CommandInfo>(StringComparer.InvariantCultureIgnoreCase);

        foreach (var cmd in _cmds.Commands)
        {
            foreach (var alias in cmd.Aliases)
                builder.TryAdd(alias, cmd);
        }

        var lookup = builder.ToFrozenDictionary(StringComparer.InvariantCultureIgnoreCase);
        _lookups.AddOrUpdate(_cmds, lookup);
        return lookup;
    }
}
