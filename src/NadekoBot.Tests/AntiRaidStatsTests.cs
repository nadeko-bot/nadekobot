using System.Linq;
using Discord;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class AntiRaidStatsTests
{
    [Test]
    public void EachRaid_IsCaughtAtTheThreshold()
    {
        const int threshold = 5;
        var stats = new AntiRaidStats { AntiRaidSettings = new AntiRaidSetting { UserThreshold = threshold } };

        var slow = Substitute.For<IGuildUser>();
        Assert.That(stats.AddJoin(slow), Is.Empty);
        Assert.That(stats.AddJoin(slow), Is.Null);
        stats.ExpireJoin(slow);

        for (var raid = 0; raid < 3; raid++)
        {
            var users = Enumerable.Range(0, threshold).Select(_ => Substitute.For<IGuildUser>()).ToArray();

            foreach (var user in users[..^1])
                Assert.That(stats.AddJoin(user), Is.Empty);
            Assert.That(stats.AddJoin(users[^1]), Is.EquivalentTo(users));

            foreach (var user in users)
                stats.ExpireJoin(user);
        }
    }
}
