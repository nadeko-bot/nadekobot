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
    }
}
