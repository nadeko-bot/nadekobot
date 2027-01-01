using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using NadekoBot.Modules.Help;

namespace NadekoBot.Modules.Utility.AiAgent;

// Reads the list at the first use, so a bot without the agent pays nothing for the search.
public sealed class CommandSearchService(ShardData shardData, CommandService commandService) : INService
{
    private const string COMMAND_LIST_PATH = "data/commandlist.json";
    private const int MAX_EDIT_NAME_LENGTH = 32;

    private readonly record struct FileStamp(DateTime WrittenAt, long Length);

    // One reference, so a request during a reload never sees the parts of two lists.
    private sealed record LoadedList(
        FileStamp Stamp,
        KeywordIndex<CommandEntry> Index,
        FrozenDictionary<string, CommandEntry> ByAlias,
        string Names);

    private readonly Lock _loadLock = new();
    private volatile LoadedList? _loaded;

    // Used only under the lock. Without it, each search reads and logs a broken file again.
    private FileStamp? _badStamp;

    public bool IsReady
        => GetListInternal() is not null;

    // "Module: name, name" for each module. The model picks better search words when it sees which commands exist.
    public string? CommandNames
        => GetListInternal()?.Names;

    // Shard 0 writes the list again at each start, so each use checks the file.
    private LoadedList? GetListInternal()
    {
        var loaded = _loaded;
        if (GetStampInternal() is not { } stamp || loaded?.Stamp == stamp)
            return loaded;

        lock (_loadLock)
        {
            loaded = _loaded;
            if (loaded?.Stamp == stamp || _badStamp == stamp)
                return loaded;

            try
            {
                var commands = ParseCommandList(File.ReadAllBytes(COMMAND_LIST_PATH));
                if (shardData.IsFluxer)
                {
                    // Both platforms read the same file.
                    var unavailable = DiscordOnlyAttribute.GetNames(commandService);
                    commands = Array.FindAll(commands, x => !unavailable.Contains(x.Aliases[0]));
                }

                if (commands.Length == 0)
                {
                    _badStamp = stamp;
                    Log.Warning("CommandSearch: No commands found in {Path}", COMMAND_LIST_PATH);
                    return loaded;
                }

                return _loaded = new(
                    stamp,
                    new(commands, GetFieldsInternal),
                    BuildAliasMapInternal(commands),
                    BuildNamesInternal(commands));
            }
            catch (Exception ex)
            {
                // A read error can pass, so the next use tries again.
                if (ex is not (IOException or UnauthorizedAccessException))
                    _badStamp = stamp;

                Log.Error(ex, "CommandSearch: Could not read {Path}", COMMAND_LIST_PATH);
                return loaded;
            }
        }
    }

    private static FileStamp? GetStampInternal()
    {
        var file = new FileInfo(COMMAND_LIST_PATH);
        return file.Exists ? new(file.LastWriteTimeUtc, file.Length) : null;
    }

    private static KeywordFields GetFieldsInternal(CommandEntry cmd)
    {
        var ps = new StringBuilder();
        foreach (var overload in cmd.Params)
        {
            foreach (var p in overload)
                ps.Append(p.Name).Append(' ').Append(p.Desc).Append(' ');
        }

        return new(cmd.Aliases, cmd.Description, cmd.Module + " " + cmd.Submodule, ps.ToString(), string.Join(' ', cmd.Usage));
    }

    private static string BuildNamesInternal(CommandEntry[] commands)
    {
        var sb = new StringBuilder();
        string? module = null;
        foreach (var cmd in commands)
        {
            if (cmd.Module == module)
            {
                sb.Append(", ").Append(cmd.Aliases[0]);
                continue;
            }

            if (module is not null)
                sb.Append('\n');

            module = cmd.Module;
            sb.Append(module).Append(": ").Append(cmd.Aliases[0]);
        }

        return sb.ToString();
    }

    private static FrozenDictionary<string, CommandEntry> BuildAliasMapInternal(CommandEntry[] commands)
    {
        var map = new Dictionary<string, CommandEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in commands)
        {
            foreach (var alias in cmd.Aliases)
                map.TryAdd(alias, cmd);
        }

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public CommandEntry[] Search(string query, int topK = 5)
        => GetListInternal()?.Index.Search(query, topK) ?? [];

    public CommandEntry? FindByName(string name)
        => GetListInternal() is { } list && list.ByAlias.TryGetValue(name, out var entry) ? entry : null;

    public List<string> SuggestNames(string text, int count)
    {
        var names = new List<string>(count);
        var span = text.AsSpan().Trim();
        var space = span.IndexOfAny(' ', '\n', '\t');
        var name = space < 0 ? span : span[..space];

        if (GetListInternal()?.ByAlias is { } map && name.Length is > 0 and <= MAX_EDIT_NAME_LENGTH)
        {
            var maxDistance = Math.Max(1, name.Length / 3);
            var close = new List<(int Distance, string Name)>();
            foreach (var (alias, entry) in map)
            {
                if (alias.Length > MAX_EDIT_NAME_LENGTH || Math.Abs(alias.Length - name.Length) > maxDistance)
                    continue;

                var distance = EditDistanceInternal(name, alias);
                if (distance <= maxDistance)
                    close.Add((distance, entry.Aliases[0]));
            }

            close.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
            foreach (var (_, n) in close)
            {
                if (names.Count >= count)
                    return names;
                if (!names.Contains(n, StringComparer.OrdinalIgnoreCase))
                    names.Add(n);
            }
        }

        foreach (var hit in Search(text, count))
        {
            if (names.Count >= count)
                break;
            if (!names.Contains(hit.Aliases[0], StringComparer.OrdinalIgnoreCase))
                names.Add(hit.Aliases[0]);
        }

        return names;
    }

    private static int EditDistanceInternal(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        Span<int> prev = stackalloc int[MAX_EDIT_NAME_LENGTH + 1];
        Span<int> cur = stackalloc int[MAX_EDIT_NAME_LENGTH + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            var ca = char.ToLowerInvariant(a[i - 1]);
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = ca == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
            }

            var tmp = prev;
            prev = cur;
            cur = tmp;
        }

        return prev[b.Length];
    }

    // run_command adds the guild prefix; an interior prefix, as in ".doas @x .give", is an argument and stays.
    private static string StripLeadingPrefixInternal(string s)
        => s.StartsWith(CommandListGenerator.DefaultPrefix, StringComparison.Ordinal)
            ? s[CommandListGenerator.DefaultPrefix.Length..]
            : s;

    private static string[] ReadStringsInternal(JsonElement cmd, string property, bool stripPrefix)
    {
        if (!cmd.TryGetProperty(property, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var result = new string[el.GetArrayLength()];
        var i = 0;
        foreach (var item in el.EnumerateArray())
        {
            var s = item.GetString() ?? "";
            result[i++] = stripPrefix ? StripLeadingPrefixInternal(s) : s;
        }

        return result;
    }

    private static CommandParam[][] ReadParamsInternal(JsonElement cmd)
    {
        if (!cmd.TryGetProperty("Params", out var el) || el.ValueKind != JsonValueKind.Array)
            return [];

        var overloads = new List<CommandParam[]>(el.GetArrayLength());
        foreach (var overload in el.EnumerateArray())
        {
            if (overload.ValueKind != JsonValueKind.Object)
            {
                overloads.Add([]);
                continue;
            }

            var ps = new List<CommandParam>();
            foreach (var p in overload.EnumerateObject())
                ps.Add(new(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : ""));

            overloads.Add(ps.ToArray());
        }

        return overloads.ToArray();
    }

    public static CommandEntry[] ParseCommandList(byte[] jsonBytes)
    {
        using var doc = JsonDocument.Parse(jsonBytes);

        var entries = new List<CommandEntry>();
        foreach (var module in doc.RootElement.EnumerateObject())
        {
            foreach (var cmd in module.Value.EnumerateArray())
            {
                var aliases = ReadStringsInternal(cmd, "Aliases", stripPrefix: true);

                var desc = cmd.TryGetProperty("Description", out var descEl)
                    ? descEl.GetString() ?? ""
                    : "";

                var usage = ReadStringsInternal(cmd, "Usage", stripPrefix: true);

                var submodule = cmd.TryGetProperty("Submodule", out var subEl)
                    ? subEl.GetString() ?? ""
                    : "";

                var moduleName = module.Name;
                var requirements = ReadStringsInternal(cmd, "Requirements", stripPrefix: false);

                if (aliases.Length == 0 || requirements.Contains(NoAiAgentAttribute.REQUIREMENT))
                    continue;

                entries.Add(new CommandEntry(
                    aliases,
                    desc,
                    usage,
                    ReadParamsInternal(cmd),
                    ReadStringsInternal(cmd, "Options", stripPrefix: false),
                    moduleName,
                    submodule,
                    requirements));
            }
        }

        return entries.ToArray();
    }
}

public sealed record CommandParam(string Name, string Desc);

// Usage holds the examples, and their count can differ from the count of Params overloads.
public sealed record CommandEntry(
    string[] Aliases,
    string Description,
    string[] Usage,
    CommandParam[][] Params,
    string[] Options,
    string Module,
    string Submodule,
    string[] Requirements);
