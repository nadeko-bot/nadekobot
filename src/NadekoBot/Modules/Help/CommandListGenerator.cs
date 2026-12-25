#nullable disable
using System.Globalization;
using System.Text;
using Nadeko.Common.Medusa;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Modules.Patronage;
using NadekoBot.Modules.Utility.AiAgent;
using Newtonsoft.Json;

namespace NadekoBot.Modules.Help;

public sealed partial class CommandListGenerator(
    CommandService cmds,
    IMedusaLoaderService medusae,
    IBotStrings strings,
    ShardData shardData,
    IPubSub pubSub,
    IPatronageService patronage
) : INService, IReadyExecutor
{
    public async Task OnReadyAsync()
    {
        if (!shardData.RunsBotJobs)
            return;

        await Task.Delay(5_000);
        await RefreshCommandListFileAsync();
    }

    // The prefix baked into the persisted list. The AI agent's command loader strips
    // this leading prefix and run_command re-applies the guild's actual prefix, so the
    // on-disk file stays a stable prefixed source for external consumers (docs/website).
    public const string DefaultPrefix = ".";

    // Persisted list consumed by the AI agent's command search (and external docs).
    public async Task RefreshCommandListFileAsync()
    {
        await WriteCommandListFileAsync("data/commandlist.json", patronage.IsEnabled);

        // Shards which became ready before this write indexed the previous list.
        await pubSub.Pub(CommandSearchService.ReloadKey, true);
    }

    // The same bytes on every OS, so the copy in the repository (which nadeko.bot shows and CI
    // compares with `NadekoBot --commandlist`) changes only when a command or its strings change.
    public async Task WriteCommandListFileAsync(string path, bool patronageEnabled)
    {
        var readableData = BuildCommandListJsonInternal(DefaultPrefix, CultureInfo.InvariantCulture, patronageEnabled)
            .ReplaceLineEndings("\n") + "\n";

        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, readableData);
        File.Move(tempPath, path, overwrite: true);
    }

    // Human-readable downloadable list for .commandlist. Includes the prefix; not persisted.
    public Stream GenerateCommandListStream(string prefix, CultureInfo culture)
        => new MemoryStream(Encoding.ASCII.GetBytes(BuildCommandListJsonInternal(prefix, culture, patronage.IsEnabled)));

    private string BuildCommandListJsonInternal(string prefix, CultureInfo culture, bool patronageEnabled)
    {
        // order commands by top level module name
        // and make a dictionary of <ModuleName, Array<JsonCommandData>>
        var cmdData = cmds.Commands.GroupBy(x => x.Module.GetTopLevelModule().Name)
            .OrderBy(x => x.Key)
            .ToDictionary(x => x.Key,
                x => x.DistinctBy(c => c.Aliases.First())
                    .Select(com =>
                    {
                        List<string> optHelpStr = null;

                        var opt = CommandsUtilityService.GetNadekoOptionType(com.Attributes);
                        if (opt is not null)
                            optHelpStr = CommandsUtilityService.GetCommandOptionHelpList(opt);

                        return new CommandJsonObject
                        {
                            Aliases = com.Aliases.Select(alias => prefix + alias).ToArray(),
                            Description = com.RealSummary(strings, medusae, culture, prefix),
                            Usage = com.RealRemarksArr(strings, medusae, culture, prefix),
                            Params = GetParamsInternal(com, culture),
                            Submodule = com.Module.Name,
                            Module = com.Module.GetTopLevelModule().Name,
                            Options = optHelpStr,
                            Requirements = CommandsUtilityService.GetCommandRequirements(com, patronageEnabled)
                        };
                    })
                    .ToList());

        return JsonConvert.SerializeObject(cmdData, Formatting.Indented);
    }

    // The strings of a command are keyed by its Summary. A medusa keeps its own strings without parameters.
    private Dictionary<string, string>[] GetParamsInternal(CommandInfo com, CultureInfo culture)
    {
        if (com.Remarks?.StartsWith("medusa///", StringComparison.Ordinal) ?? false)
            return null;

        return strings.GetCommandStrings(com.Summary, culture)?.Params?
            .Select(static o => o?.ToDictionary(static p => p.Key, static p => p.Value?.Desc ?? "") ?? [])
            .ToArray();
    }
}