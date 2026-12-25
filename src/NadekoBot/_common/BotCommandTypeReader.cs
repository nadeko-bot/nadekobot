#nullable disable
using System.Collections.Frozen;

namespace NadekoBot.Common.TypeReaders;

public sealed class CommandTypeReader : NadekoTypeReader<CommandInfo>
{
    // Each platform has its own commands, and a medusa changes both.
    private static int _version;

    private sealed record Lookup(int Version, FrozenDictionary<string, CommandInfo> Commands);

    private Lookup _lookup;

    private readonly CommandService _cmds;
    private readonly ICommandHandler _handler;

    public CommandTypeReader(ICommandHandler handler, CommandService cmds)
    {
        _handler = handler;
        _cmds = cmds;
    }

    // Medusa adds and removes modules at runtime, and CommandService raises no event for it.
    public static void Invalidate()
        => Interlocked.Increment(ref _version);

    public override ValueTask<TypeReaderResult<CommandInfo>> ReadAsync(ICommandContext ctx, string input)
    {
        var prefix = _handler.GetPrefix(ctx.Guild);
        if (!input.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase))
            return new(TypeReaderResult.FromError<CommandInfo>(CommandError.ParseFailed, "No such command found."));

        input = input[prefix.Length..];

        var lookup = Volatile.Read(ref _lookup);
        if (lookup is null || lookup.Version != Volatile.Read(ref _version))
            lookup = Rebuild();

        if (!lookup.Commands.TryGetValue(input, out var cmd))
            return new(TypeReaderResult.FromError<CommandInfo>(CommandError.ParseFailed, "No such command found."));

        return new(TypeReaderResult.FromSuccess(cmd));
    }

    private Lookup Rebuild()
    {
        var version = Volatile.Read(ref _version);
        var builder = new Dictionary<string, CommandInfo>(StringComparer.InvariantCultureIgnoreCase);

        foreach (var cmd in _cmds.Commands)
        {
            foreach (var alias in cmd.Aliases)
                builder.TryAdd(alias, cmd);
        }

        var lookup = new Lookup(version, builder.ToFrozenDictionary(StringComparer.InvariantCultureIgnoreCase));
        Volatile.Write(ref _lookup, lookup);
        return lookup;
    }
}
