using System;
using System.Linq;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Tests.Waifu;
using NUnit.Framework;

namespace NadekoBot.Tests.Administration;

public class WarnEditTests
{
    private const ulong GUILD_ID = 10;
    private const ulong USER_ID = 100;
    private const ulong OTHER_USER_ID = 200;

    private TestDbService _db = null!;
    private UserPunishService _svc = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();
        _svc = new UserPunishService(null!, _db, null!, null!, null!, null!, null!);
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    private async Task AddWarningAsync(ulong userId, string reason, int daysAgo)
    {
        await using var ctx = _db.GetDbContext();
        await ctx.GetTable<Warning>()
                 .InsertAsync(() => new()
                 {
                     GuildId = GUILD_ID,
                     UserId = userId,
                     Reason = reason,
                     Forgiven = false,
                     Moderator = "mod",
                     Weight = 1,
                     DateAdded = DateTime.UtcNow.AddDays(-daysAgo),
                 });
    }

    [Test]
    public async Task WarnEdit_ChangesOnlyTheWarningAtTheWarnlogIndex_AndHideModIsPerServer()
    {
        Assert.That(await _svc.ToggleHideModAsync(GUILD_ID), Is.True);
        Assert.That(await _svc.IsModHiddenAsync(GUILD_ID), Is.True);
        Assert.That(await _svc.IsModHiddenAsync(GUILD_ID + 1), Is.False);
        Assert.That(await _svc.ToggleHideModAsync(GUILD_ID), Is.False);
        Assert.That(await _svc.IsModHiddenAsync(GUILD_ID), Is.False);

        await AddWarningAsync(USER_ID, "oldest", 3);
        await AddWarningAsync(USER_ID, "middle", 2);
        await AddWarningAsync(USER_ID, "newest", 1);
        await AddWarningAsync(OTHER_USER_ID, "other", 0);

        Assert.That(await _svc.WarnEditAsync(GUILD_ID, USER_ID, 1, "fixed"), Is.True);
        Assert.That(await _svc.WarnEditAsync(GUILD_ID, USER_ID, 3, "nothing"), Is.False);
        Assert.That(await _svc.WarnEditAsync(GUILD_ID + 1, USER_ID, 0, "nothing"), Is.False);

        await using var ctx = _db.GetDbContext();
        var reasons = await ctx.GetTable<Warning>()
                               .OrderByDescending(x => x.DateAdded)
                               .Select(x => x.Reason)
                               .ToArrayAsyncLinqToDB();

        Assert.That(reasons, Is.EqualTo(new[] { "other", "newest", "fixed", "oldest" }));
    }

    [Test]
    public async Task ModNote_HasNoWeight_ShowsInTheWarnlog_AndIsNotAWarnedUser()
    {
        await AddWarningAsync(USER_ID, "spam", 2);
        await _svc.AddModNoteAsync(GUILD_ID, USER_ID, WarningKind.Ban, "mod", null!);
        await _svc.AddModNoteAsync(GUILD_ID, OTHER_USER_ID, WarningKind.Kick, "mod", new string('a', 1500));

        var log = _svc.UserWarnings(GUILD_ID, USER_ID);
        Assert.That(log.Select(x => (x.Kind, x.Weight, x.Reason)),
            Is.EqualTo(new[] { (WarningKind.Ban, 0L, "-"), (WarningKind.Warning, 1L, "spam") }));
        Assert.That(await _svc.GetCurrentWarnCount(GUILD_ID, USER_ID), Is.EqualTo(1));
        Assert.That(_svc.WarnlogAll(GUILD_ID).Select(x => x.Key), Is.EqualTo(new[] { USER_ID }));

        var kick = _svc.UserWarnings(GUILD_ID, OTHER_USER_ID).Single();
        Assert.That(kick.Reason, Has.Length.EqualTo(UserPunishService.MAX_WARN_REASON_LENGTH));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _svc.AddModNoteAsync(GUILD_ID, USER_ID, WarningKind.Warning, "mod", "x"));
    }
}
