using System.IO;
using System.Threading.Tasks;
using Nadeko.Common;
using NadekoBot.Modules.Utility.AiAgent.Prompts;
using NUnit.Framework;

namespace NadekoBot.Tests;

public class PromptLibraryTests
{
    private string _tempDir = null!;
    private PromptLibrary _lib = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nadeko-prompt-tests-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        _lib = PromptLibrary.Create(new EventPubSub(), _tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Test]
    public async Task Files_LoadInFullAMissingFileIsEmptyAndAWriteRejectsOversizeContent()
    {
        var huge = new string('x', 25 * 1024);
        File.WriteAllText(Path.Combine(_tempDir, "SOUL.md"), huge);

        await _lib.ReloadAsync();

        Assert.That(_lib.GetSoul().Length, Is.EqualTo(huge.Length));
        Assert.That(_lib.Read(PromptKind.Operator), Is.Empty);

        File.WriteAllText(Path.Combine(_tempDir, "SOUL.md"), "soul content");
        File.WriteAllText(Path.Combine(_tempDir, "OPERATOR.md"), "operator content");

        await _lib.ReloadAsync();

        Assert.That(_lib.GetSoul(), Is.EqualTo("soul content"));
        Assert.That(_lib.Read(PromptKind.Soul), Is.EqualTo("soul content"));
        Assert.That(_lib.GetOperatorDoc(), Is.EqualTo("operator content"));

        File.Delete(Path.Combine(_tempDir, "SOUL.md"));
        File.Delete(Path.Combine(_tempDir, "OPERATOR.md"));
        var ok = _lib.TryWrite(PromptKind.Soul, "You are Nadeko.", out var error);

        Assert.That(ok, Is.True, error);
        Assert.That(File.ReadAllText(Path.Combine(_tempDir, "SOUL.md")), Is.EqualTo("You are Nadeko."));

        ok = _lib.TryWrite(PromptKind.Operator, "Be helpful.", out error);

        Assert.That(ok, Is.True, error);
        Assert.That(File.ReadAllText(Path.Combine(_tempDir, "OPERATOR.md")), Is.EqualTo("Be helpful."));

        ok = _lib.TryWrite(PromptKind.Soul, new string('x', 25 * 1024), out error);

        Assert.That(ok, Is.False);
        Assert.That(error, Does.Contain("limit"));

        // an old config: the prompt moves, also when the owner only added a line to the first text of the bot
        var config = Path.Combine(_tempDir, "ai-agent.yml");
        var soul = Path.Combine(_tempDir, "SOUL.md");
        const string old = "You are {botName}, a helpful Discord bot assistant.\nDISCORD FORMATTING:\nCOMMAND EXECUTION:\nSpeak like a pirate: \"arr\"";
        File.WriteAllText(config, "version: 5\nsystemPrompt: |-\n  " + old.Replace("\n", "\n  ") + "\nenabled: true\n");

        Assert.That(OldSystemPrompt.TryMove(config, soul), Is.True);
        Assert.That(File.ReadAllText(soul), Is.EqualTo(old));
        Assert.That(File.ReadAllText(soul + ".bak"), Is.EqualTo("You are Nadeko."));

        // each shard does it, and the second one must not put the new text into the copy
        Assert.That(OldSystemPrompt.TryMove(config, soul), Is.True);
        Assert.That(File.ReadAllText(soul + ".bak"), Is.EqualTo("You are Nadeko."));

        Assert.That(File.Exists(config + ".old"), Is.False);
        Assert.That(OldSystemPrompt.TryMove(config, Path.Combine(config, "SOUL.md")), Is.False);
        Assert.That(OldSystemPrompt.Read(File.ReadAllText(config + ".old")), Is.EqualTo(old));
    }
}
