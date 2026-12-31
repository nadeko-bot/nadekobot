using System.Security.Cryptography;
using System.Text;

namespace NadekoBot.Modules.Utility.AiAgent.Prompts;

// Up to version 6 of ai-agent.yml, the prompt of the owner was in the config. Now it is in SOUL.md.
public static class OldSystemPrompt
{
    public const string KEY = "systemPrompt";

    // The two texts which the bot shipped, without the differences in white space.
    private static readonly string[] _defaultHashes =
    [
        "B1842F851029A6B3B8AA6F1C9907677D4A451810B0E33CDC505C525186853101",
        "5E054A4F45D955CA1296870D0833B002825AFF42C061B0759F5AE89673CE9111"
    ];

    // Null when the text has no prompt, or a prompt which the owner did not change.
    public static string? Read(string configYaml)
    {
        var values = new YamlDotNet.Serialization.DeserializerBuilder()
                     .Build()
                     .Deserialize<Dictionary<string, object?>?>(configYaml);

        if (values?.GetValueOrDefault(KEY) is not string prompt || string.IsNullOrWhiteSpace(prompt))
            return null;

        var words = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return _defaultHashes.Contains(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(words)))) ? null : prompt;
    }

    // False when the prompt is still only in the config.
    public static bool TryMove(string configPath, string soulPath)
    {
        try
        {
            if (!File.Exists(configPath) || Read(File.ReadAllText(configPath)) is not { } prompt)
                return true;

            var current = File.Exists(soulPath) ? File.ReadAllText(soulPath) : null;
            if (current == prompt)
                return true;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(soulPath))!);
            if (!string.IsNullOrWhiteSpace(current) && current != DefaultPrompts.Soul)
                WriteInternal(soulPath + ".bak", current);

            WriteInternal(soulPath, prompt);
            Log.Information("Moved the custom {Key} of {Config} to {Path}", KEY, configPath, soulPath);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not move {Key} of {Config} to {Path}. The next start tries again", KEY, configPath, soulPath);
            KeepCopyInternal(configPath);
            return false;
        }
    }

    // Until the next start, each change of a setting saves the config without the prompt.
    private static void KeepCopyInternal(string configPath)
    {
        var copy = configPath + ".old";
        try
        {
            if (File.Exists(copy))
                return;

            File.Copy(configPath, copy);
            Log.Information("The old config with its {Key} is also in {Copy}", KEY, copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another shard can make the copy at the same moment.
            if (!File.Exists(copy))
                Log.Warning(ex, "Could not copy {Config}", configPath);
        }
    }

    // All shards can do this at the same time, so each one has its own temporary file.
    private static void WriteInternal(string path, string text)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}
