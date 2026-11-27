using System.Linq;
using NadekoBot.Modules.Permissions.Services;
using NUnit.Framework;

namespace NadekoBot.Tests.Permissions;

[TestFixture]
public sealed class FilteredWordsTests
{
    [Test]
    public void Toggle_ChecksTheLimitsOnlyWhenItAdds()
    {
        var set = new FilteredWordSet();

        Assert.That(set.Toggle("bad*"), Is.EqualTo(FilterWordResult.Added));
        Assert.That(set.Toggle("BAD*"), Is.EqualTo(FilterWordResult.Removed));
        Assert.That(set.Toggle("*ab*"), Is.EqualTo(FilterWordResult.InvalidWildcard));
        Assert.That(set.Toggle("*b*d"), Is.EqualTo(FilterWordResult.InvalidWildcard));
        Assert.That(set.Toggle("ba d*"), Is.EqualTo(FilterWordResult.InvalidWildcard));
        Assert.That(set.Toggle("*a\u200B\u200Bb*"), Is.EqualTo(FilterWordResult.InvalidWildcard));
        Assert.That(set.Toggle("f*ck"), Is.EqualTo(FilterWordResult.Added));
        Assert.That(set.Toggle(new string('a', 65)), Is.EqualTo(FilterWordResult.TooLong));
        Assert.That(set.Toggle(new string('a', 64)), Is.EqualTo(FilterWordResult.Added));

        for (var i = 0; i < 50; i++)
            Assert.That(set.Toggle($"word{i}*"), Is.EqualTo(FilterWordResult.Added));

        Assert.That(set.Toggle("*more"), Is.EqualTo(FilterWordResult.WildcardLimit));
        Assert.That(set.Toggle("plain"), Is.EqualTo(FilterWordResult.Added));
        Assert.That(set.Toggle("word0*"), Is.EqualTo(FilterWordResult.Removed));
        Assert.That(set.Toggle("*more"), Is.EqualTo(FilterWordResult.Added));
        Assert.That(set.Snapshot.WildcardCount, Is.EqualTo(50));

        // saved words load even when they break the limits, and an invalid wildcard keeps its exact meaning
        var loaded = new FilteredWordSet();
        loaded.Load([new string('x', 80), "*", "*ab", null]);
        loaded.Load(["ignored"]);
        Assert.That(loaded.Snapshot.All, Has.Count.EqualTo(3));
        Assert.That(loaded.Snapshot.WildcardCount, Is.Zero);
        Assert.That(loaded.Snapshot.Matches("say *ab"), Is.True);
        Assert.That(loaded.Toggle(new string('x', 80)), Is.EqualTo(FilterWordResult.Removed));
    }

    [Test]
    public void Matches_ExactWordsAndWildcards()
    {
        var words = new FilteredWords(["exact", "pre*", "*fix", "*mid*", "f*ck", "*café*"]);

        Assert.That(words.Matches("an EXACT word"), Is.True);
        Assert.That(words.Matches("exactly"), Is.False);
        Assert.That(words.Matches("hello\nexact"), Is.True);
        Assert.That(words.Matches("ex\u200Bact"), Is.True);
        Assert.That(words.Matches("PREview"), Is.True);
        Assert.That(words.Matches("p\u200Breview"), Is.True);
        Assert.That(words.Matches("le CAFE\u0301 noir"), Is.True);
        Assert.That(words.Matches("le cafe noir"), Is.False);
        Assert.That(words.Matches("spree"), Is.False);
        Assert.That(words.Matches("a suffix"), Is.True);
        Assert.That(words.Matches("fixed"), Is.False);
        Assert.That(words.Matches("amidst"), Is.True);
        Assert.That(words.Matches("a mi d"), Is.False);
        Assert.That(words.Matches("what the f*ck"), Is.True);
        Assert.That(words.Matches("what the fock"), Is.False);
        Assert.That(words.Matches(""), Is.False);
        Assert.That(FilteredWords.Empty.Matches("exact"), Is.False);
        Assert.That(words.All.First(), Is.EqualTo("*café*"));
    }
}
