#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Hosted;
using NadekoBot.Hosted.Endpoints;
using NadekoBot.Modules.Administration;
using NadekoBot.Modules.Administration.Services;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class ApiHealthActivityTests
{
    private const ulong GUILD = 1;
    private const ulong OTHER_GUILD = 2;
    private const int BOT_HIERARCHY = 10;

    private static readonly DateTimeOffset _start = new(2026, 10, 14, 10, 30, 0, TimeSpan.Zero);

    private TestDbService _db = null!;
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new TestDbService();
        _dir = Path.Combine(Path.GetTempPath(), "nadeko-activity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public void Health_ReportsEachIssueMergesEqualChecksAndListsProblemsFirst()
    {
        var guild = new FakeGuild(
            new GuildPermissions(viewChannel: true, sendMessages: true, manageRoles: true, kickMembers: true),
            topRoleId: 50,
            roles: new()
            {
                [1] = new HealthRole(5, false, false),
                [2] = new HealthRole(BOT_HIERARCHY + 2, false, false),
                [3] = new HealthRole(1, true, false)
            },
            channels: new()
            {
                [100] = new ChannelPermissions(viewChannel: true, sendMessages: true, embedLinks: true),
                [101] = new ChannelPermissions(viewChannel: true, sendMessages: true),
                [102] = new ChannelPermissions(sendMessages: true)
            });

        var sources = HealthSources.Empty with
        {
            Greets =
            [
                new(GreetType.Greet, true, 103, "hi"),
                new(GreetType.Bye, true, 101, "bye %user%"),
                new(GreetType.Boost, true, 101, """{"embeds":[{"description":"thanks"}]}"""),
                new(GreetType.GreetDm, true, null, "hi")
            ],
            XpRewardRoles = [1, 1, 2],
            NotifyChannels = [null, 102],
            Punishments =
            [
                new(PunishmentAction.Kick, null),
                new(PunishmentAction.Ban, null),
                new(PunishmentAction.AddRole, null),
                new(PunishmentAction.AddRole, 3)
            ],
            AutoAssignRoles = [4],
            MuteRoleId = 4,
            ReactionRoles = [new(102, 1)],
            ButtonRoles = [new(102, 1)],
            LogChannels = [100],
            KickLog = true
        };

        var dto = GuildHealth.Evaluate(guild, sources, new HealthTimersDto(0, 0, 0, null));
        var checks = dto.Checks.Select(static c => (c.Feature, c.Status, c.Issue, c.Permission, c.ChannelId, c.RoleId, c.Count))
            .ToArray();

        Assert.That(checks, Is.EquivalentTo(new (string, string, string?, string?, string?, string?, int)[]
        {
            ("greet", "broken", "channel_missing", null, "103", null, 1),
            ("bye", "warning", "channel_no_access", "EmbedLinks", "101", null, 1),
            ("boost", "broken", "channel_no_access", "EmbedLinks", "101", null, 1),
            ("greetDm", "ok", null, null, null, null, 1),
            ("xpRewards", "ok", null, null, null, "1", 2),
            ("xpRewards", "broken", "role_above_bot", null, null, "2", 1),
            ("levelUpNotify", "ok", null, null, null, null, 1),
            ("levelUpNotify", "broken", "channel_no_access", "ViewChannel", "102", null, 1),
            ("warnPunishments", "ok", null, null, null, null, 1),
            ("warnPunishments", "broken", "missing_permission", "BanMembers", null, null, 1),
            ("warnPunishments", "broken", "role_missing", null, null, null, 1),
            ("warnPunishments", "broken", "role_managed", null, null, "3", 1),
            ("autoAssign", "broken", "role_missing", null, null, "4", 1),
            ("muteRole", "warning", "role_missing", null, null, "4", 1),
            ("reactionRoles", "broken", "channel_no_access", "ViewChannel", "102", "1", 1),
            ("buttonRoles", "ok", null, null, "102", "1", 1),
            ("log", "ok", null, null, "100", null, 1),
            ("log", "warning", "missing_permission", "ViewAuditLog", null, null, 1),
            ("selfAssign", "off", null, null, null, null, 0),
            ("streamNotify", "off", null, null, null, null, 0),
            ("repeaters", "off", null, null, null, null, 0)
        }));

        var order = new[] { "broken", "warning", "off", "ok" };
        var ranks = dto.Checks.Select(c => Array.IndexOf(order, c.Status)).ToArray();
        Assert.That(ranks, Is.Ordered);

        Assert.That(dto.Bot.RoleId, Is.EqualTo("50"));
        Assert.That(dto.Bot.RolePosition, Is.EqualTo(BOT_HIERARCHY));
        Assert.That(dto.Bot.Administrator, Is.False);
        Assert.That(dto.Bot.Missing, Is.EqualTo(new[]
        {
            "EmbedLinks", "AttachFiles", "ReadMessageHistory", "AddReactions", "ManageMessages", "ManageChannels",
            "BanMembers", "ModerateMembers", "MuteMembers"
        }));

        var admin = GuildHealth.Evaluate(new FakeGuild(new GuildPermissions(administrator: true), null, new(), new()),
            HealthSources.Empty,
            new HealthTimersDto(0, 0, 0, null));
        Assert.That(admin.Bot.Missing, Is.Empty);
        Assert.That(admin.Bot.RoleId, Is.Null);
        Assert.That(admin.Checks.Select(static c => c.Status), Is.All.EqualTo("off"));
    }

    [Test]
    public void Health_CapsTheChecksAndMarksMemberFeaturesWithoutTheMembersIntent()
    {
        {
            var repeaters = Enumerable.Range(0, GuildHealth.MAX_CHECKS + 100)
                .Select(static i => new RepeaterSource((ulong)(1000 + i), "x"))
                .ToArray();
            var guild = new FakeGuild(new GuildPermissions(administrator: true),
                null,
                new(),
                new() { [100] = new ChannelPermissions(viewChannel: true, sendMessages: true, embedLinks: true) });
            var sources = HealthSources.Empty with { Repeaters = repeaters, LogChannels = [100] };

            var dto = GuildHealth.Evaluate(guild, sources, new HealthTimersDto(0, 0, 0, null));

            Assert.That(dto.Checks, Has.Count.EqualTo(GuildHealth.MAX_CHECKS));
            Assert.That(dto.Checks.Select(static c => c.Feature).Distinct().Count(), Is.EqualTo(Enum.GetValues<HealthFeature>().Length));
            Assert.That(dto.Checks.Single(static c => c.Feature == "log").Status, Is.EqualTo("ok"));
        }

        {
            var guild = new FakeGuild(new GuildPermissions(administrator: true),
                null,
                new() { [1] = new HealthRole(1, false, false) },
                new() { [100] = new ChannelPermissions(viewChannel: true, sendMessages: true, embedLinks: true) });
            var sources = HealthSources.Empty with
            {
                Greets = [new(GreetType.Greet, true, 100, "hi"), new(GreetType.GreetDm, true, null, "hi")],
                AutoAssignRoles = [1],
                LogChannels = [100],
                Repeaters = [new(100, "x")]
            };
            var timers = new HealthTimersDto(0, 0, 0, null);

            var noMembers = GuildHealth.Evaluate(guild, sources, timers, new NadekoBot.Common.IntentState(true, false, true));
            var missing = noMembers.Checks.Where(static c => c.Issue == "intent_missing")
                .Select(static c => (c.Feature, c.Status, c.Intent))
                .ToArray();
            Assert.That(missing, Is.EquivalentTo(new (string, string, string?)[]
            {
                ("greet", "broken", "members"),
                ("greetDm", "broken", "members"),
                ("autoAssign", "broken", "members"),
                ("log", "warning", "members")
            }));
            Assert.That(noMembers.Checks.Single(static c => c.Feature == "repeaters").Status, Is.EqualTo("ok"));

            var all = GuildHealth.Evaluate(guild, sources, timers, NadekoBot.Common.IntentState.All);
            Assert.That(all.Checks.Select(static c => c.Issue), Has.None.EqualTo("intent_missing"));
            Assert.That(all.Checks.Select(static c => c.Intent), Is.All.Null);
        }
    }

    [Test]
    public async Task HealthSourcesAndWarnings_ReadOnlyTheGuildCountOnlyFutureTimersAndEachUtcDay()
    {
        var now = _start.UtcDateTime;
        await using (var ctx = _db.GetDbContext())
        {
            ctx.AddRange(
                new GreetSettings { GuildId = GUILD, GreetType = GreetType.Bye, IsEnabled = true, ChannelId = 5, MessageText = "bye" },
                new GreetSettings { GuildId = GUILD, GreetType = GreetType.Greet, IsEnabled = false, ChannelId = 6 },
                new GreetSettings { GuildId = OTHER_GUILD, GreetType = GreetType.Greet, IsEnabled = true, ChannelId = 7 },
                new Notify { GuildId = GUILD, Type = NotifyType.LevelUp, ChannelId = null },
                new Notify { GuildId = GUILD, Type = NotifyType.Protection, ChannelId = 9 },
                new WarningPunishment { GuildId = GUILD, Count = 3, Punishment = PunishmentAction.AddRole, RoleId = 11 },
                new GuildConfig { GuildId = GUILD, AutoAssignRoleIds = "12, 13", MuteRoleId = 14 },
                new Repeater { GuildId = GUILD, ChannelId = 15, Message = "hey", Interval = "01:00:00" },
                new XpSettings { GuildId = GUILD, RoleRewards = [new XpRoleReward { Level = 5, RoleId = 16 }] },
                new XpSettings { GuildId = OTHER_GUILD, RoleRewards = [new XpRoleReward { Level = 5, RoleId = 17 }] },
                new UnmuteTimer { GuildId = GUILD, UserId = 1, UnmuteAt = now.AddHours(2) },
                new UnmuteTimer { GuildId = GUILD, UserId = 2, UnmuteAt = now.AddHours(-1) },
                new UnbanTimer { GuildId = GUILD, UserId = 3, UnbanAt = now.AddHours(1) },
                new UnbanTimer { GuildId = OTHER_GUILD, UserId = 4, UnbanAt = now.AddMinutes(1) },
                new TempRole { GuildId = GUILD, UserId = 5, RoleId = 18, ExpiresAt = now.AddDays(1) });
            await ctx.SaveChangesAsync();
        }

        var src = await HealthEndpoints.ReadSourcesAsync(_db, GUILD);
        Assert.That(src.Greets, Is.EqualTo(new[] { new GreetSource(GreetType.Bye, true, 5, "bye") }));
        Assert.That(src.NotifyChannels, Is.EqualTo(new ulong?[] { null }));
        Assert.That(src.Punishments, Is.EqualTo(new[] { new PunishSource(PunishmentAction.AddRole, 11) }));
        Assert.That(src.AutoAssignRoles, Is.EqualTo(new ulong[] { 12, 13 }));
        Assert.That(src.MuteRoleId, Is.EqualTo(14));
        Assert.That(src.Repeaters, Is.EqualTo(new[] { new RepeaterSource(15, "hey") }));
        Assert.That(src.XpRewardRoles, Is.EqualTo(new ulong[] { 16 }));

        var timers = await HealthEndpoints.ReadTimersAsync(_db, GUILD, now);
        Assert.That((timers.Mutes, timers.Bans, timers.TempRoles), Is.EqualTo((1, 1, 1)));
        Assert.That(timers.NextExpiry, Is.EqualTo(now.AddHours(1)));
        Assert.That(timers.NextExpiry!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));

        var firstDay = new DateTime(2026, 10, 8, 0, 0, 0, DateTimeKind.Utc);
        await using (var ctx = _db.GetDbContext())
        {
            ctx.AddRange(
                new Warning { GuildId = GUILD, UserId = 1, Reason = "a", Moderator = "m", DateAdded = firstDay.AddMinutes(-1) },
                new Warning { GuildId = GUILD, UserId = 1, Reason = "b", Moderator = "m", DateAdded = firstDay },
                new Warning { GuildId = GUILD, UserId = 1, Reason = "kick", Moderator = "m", Weight = 0, Kind = WarningKind.Kick, DateAdded = firstDay.AddHours(1) },
                new Warning { GuildId = GUILD, UserId = 2, Reason = "c", Moderator = "m", DateAdded = firstDay.AddHours(23.9) },
                new Warning { GuildId = GUILD, UserId = 2, Reason = "d", Moderator = "m", DateAdded = firstDay.AddDays(6).AddHours(12) },
                new Warning { GuildId = GUILD, UserId = 2, Reason = "e", Moderator = "m", DateAdded = firstDay.AddDays(7) },
                new Warning { GuildId = OTHER_GUILD, UserId = 3, Reason = "f", Moderator = "m", DateAdded = firstDay.AddDays(2) });
            await ctx.SaveChangesAsync();
        }

        var unixDay = (long)(firstDay - DateTime.UnixEpoch).TotalDays;
        var counts = await ActivityEndpoints.CountWarningsPerDayAsync(_db, GUILD, unixDay, ActivityEndpoints.DEFAULT_DAYS);

        Assert.That(counts, Is.EqualTo(new long[] { 2, 0, 0, 0, 0, 0, 1 }));
    }

    [Test]
    public async Task JoinRoles_RefuseWhatAarRefusesAndReadWhatTheServicesSaveInOrder()
    {
        const ulong ROLE_A = 10, ROLE_B = 11, TOO_HIGH = 12, MANAGED = 13, EVERYONE = 14;
        var roles = new Dictionary<ulong, HealthRole>
        {
            [ROLE_A] = new(5, false, false),
            [ROLE_B] = new(6, false, false),
            [TOO_HIGH] = new(BOT_HIERARCHY, false, false),
            [MANAGED] = new(1, true, false),
            [EVERYONE] = new(0, false, true)
        };
        var guild = new FakeGuild(new GuildPermissions(manageRoles: true), topRoleId: null, roles, new());
        var noManageRoles = new FakeGuild(new GuildPermissions(viewChannel: true), topRoleId: null, roles, new());

        (FakeGuild Guild, string?[] Ids, ulong[] Saved, object? Error)[] cases =
        [
            (guild, ["11", "10"], [], null),
            (guild, [], [], null),
            (guild, ["10", "11", "12", "99"], [], ApiErrors.LimitReached),
            (guild, ["10", "x"], [], ApiErrors.InvalidValue),
            (guild, [" 10"], [], ApiErrors.InvalidValue),
            (guild, [null], [], ApiErrors.InvalidValue),
            (guild, ["10", "10"], [], ApiErrors.InvalidValue),
            (guild, ["14"], [], ApiErrors.InvalidValue),
            (guild, ["13"], [], ApiErrors.InvalidValue),
            (guild, ["99"], [], ApiErrors.RoleNotFound),
            (guild, ["12"], [], ApiErrors.MissingPermissions),
            (guild, ["12", "10"], [TOO_HIGH], null),
            (noManageRoles, ["10"], [], ApiErrors.MissingPermissions),
            (noManageRoles, ["10"], [ROLE_A], null),
            (noManageRoles, [], [ROLE_A], null)
        ];
        foreach (var (g, ids, saved, error) in cases)
            Assert.That(JoinRoleEndpoints.CheckRoles(g, ids, [..saved], out _), Is.SameAs(error), string.Join(',', ids));

        // A body without one of the fields does not bind, which the API answers with 400 bad_request.
        foreach (var body in new[] { """{"roleIds":[]}""", """{"stickyRoles":true}""", """{"roleIds":null,"stickyRoles":true}""" })
            Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize(body, ApiJsonContext.Default.SetJoinRolesRequest), body);
        Assert.That(System.Text.Json.JsonSerializer.Deserialize("""{"roleIds":["1"],"stickyRoles":false}""", ApiJsonContext.Default.SetJoinRolesRequest)!.RoleIds,
            Is.EqualTo(new[] { "1" }));

        JoinRoleEndpoints.CheckRoles(guild, ["11", "10"], [], out var parsed);
        Assert.That(parsed, Is.EqualTo(new[] { ROLE_B, ROLE_A }));

        // A read must not insert the GuildConfig row.
        var (none, noneSticky) = await JoinRoleEndpoints.ReadAsync(_db, GUILD);
        Assert.That((none.Count, noneSticky), Is.EqualTo((0, false)));
        await using (var ctx = _db.GetDbContext())
            Assert.That(await ctx.GetTable<GuildConfig>().CountAsyncLinqToDB(), Is.Zero);

        var client = Substitute.For<DiscordSocketClient>();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var aar = new AutoAssignRoleService(client, _db, new ShardData(client, creds));
        var sticky = new StickyRolesService(client, creds, _db);

        await aar.SetAarRolesAsync(GUILD, parsed);
        await sticky.ToggleStickyRoles(GUILD, true);
        var (savedIds, savedSticky) = await JoinRoleEndpoints.ReadAsync(_db, GUILD);
        Assert.That(savedIds, Is.EqualTo(new[] { ROLE_B, ROLE_A }));
        Assert.That(savedSticky, Is.True);
        Assert.That(aar.TryGetRoles(GUILD, out var cached) ? cached : null, Is.EqualTo(new[] { ROLE_B, ROLE_A }));

        await aar.SetAarRolesAsync(GUILD, []);
        var (cleared, stillSticky) = await JoinRoleEndpoints.ReadAsync(_db, GUILD);
        Assert.That((cleared.Count, stillSticky), Is.EqualTo((0, true)));
        Assert.That(aar.TryGetRoles(GUILD, out _), Is.False);
    }

    [Test]
    public async Task ServerSettings_ReadWithoutAWriteRefuseBadValuesAndRemoveThePrefix()
    {
        var client = Substitute.For<DiscordSocketClient>();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var shard = new ShardData(client, creds);
        var bss = Owner.BotPresenceTests.CreateConfig();
        var timezones = new GuildTimezoneService(_db, Substitute.For<IReplacementPatternStore>(), shard, client, bss);
        var localization = new Localization(bss, _db, shard);
        var commands = CreateCommands();

        CommandHandler CreateCommands()
            => new(client, _db, null!, bss, null!, null!, shard, IntentState.All);

        Task<ServerSettingsDto> ReadSettings()
            => ServerSettingsEndpoints.ReadAsync(GUILD, _db, commands, localization, timezones);

        var none = await ReadSettings();
        Assert.That((none.Prefix, none.Locale, none.Timezone), Is.EqualTo(((string?)null, (string?)null, (string?)null)));
        Assert.That(none.Defaults, Is.EqualTo(new ServerSettingsDefaultsDto(bss.Data.Prefix, bss.Data.DefaultLocale.Name, "Etc/UTC")));
        await using (var ctx = _db.GetDbContext())
            Assert.That(await ctx.GetTable<GuildConfig>().CountAsyncLinqToDB(), Is.Zero);

        const string longPrefix = "elevenchars";
        var old = none with { Prefix = longPrefix };
        (SetServerSettingsRequest Body, ServerSettingsDto Saved, bool Ok)[] cases =
        [
            (new(null, null, null), none, true),
            (new("nadeko ", "de-DE", "Europe/Berlin"), none, true),
            (new("!", "ts-TS", "Etc/UTC"), none, true),
            (new(null, null, "UTC"), none, true),
            (new(null, "de", "berlin"), none with { Locale = "de", Timezone = "berlin" }, true),
            (new("", null, null), none, false),
            (new("  ", null, null), none, false),
            (new(longPrefix, null, null), none, false),
            (new(longPrefix, "de-DE", null), old, true),
            (new(null, "de", null), none, false),
            (new(null, "xx-XX", null), none, false),
            (new(null, null, "berlin"), none, false),
            (new(null, null, "europe/berlin"), none, false),
            (new(null, null, "GMT Standard Time"), none, false),
            (new(null, null, "/etc/localtime"), none, false)
        ];
        foreach (var (body, saved, ok) in cases)
            Assert.That(ServerSettingsEndpoints.TryCheck(body, saved, out _), Is.EqualTo(ok), body.ToString());

        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize("""{"prefix":null,"locale":null}""", ApiJsonContext.Default.SetServerSettingsRequest));

        var guild = Substitute.For<IGuild>();
        guild.Id.Returns(GUILD);

        Task<bool> Save(string? prefix, string? locale, string? timezone)
            => ServerSettingsEndpoints.TrySaveAsync(guild, new(prefix, locale, timezone), _db, commands, localization, timezones);

        Assert.That(await Save("!", "de-DE", "Europe/Berlin"), Is.True);
        var set = await ReadSettings();
        Assert.That((set.Prefix, set.Locale, set.Timezone), Is.EqualTo(("!", "de-DE", "Europe/Berlin")));

        Assert.That(await Save(longPrefix, "fr-FR", null), Is.False);
        Assert.That(await ReadSettings(), Is.EqualTo(set));

        Assert.That(await Save(null, "de-DE", "Europe/Berlin"), Is.True);
        Assert.That(await ReadSettings(), Is.EqualTo(set with { Prefix = null }));
        Assert.That(commands.GetPrefix(GUILD), Is.EqualTo(bss.Data.Prefix));
        commands = CreateCommands();
        await commands.InitializeAsync();
        Assert.That(commands.GetPrefix(GUILD), Is.EqualTo(bss.Data.Prefix));

        await timezones.SetTimeZoneAsync(GUILD, TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time"));
        Assert.That((await ReadSettings()).Timezone, Is.EqualTo("Europe/London"));

        Assert.That(await Save(null, null, null), Is.True);
        Assert.That(await ReadSettings(), Is.EqualTo(none));
    }

    [Test]
    public async Task SelfRoles_ReplaceTheWholeListOnlyWhenEachCheckPasses()
    {
        const ulong ROLE_A = 10, ROLE_B = 11, TOO_HIGH = 12, MANAGED = 13, EVERYONE = 14;
        var roles = new Dictionary<ulong, HealthRole>
        {
            [ROLE_A] = new(5, false, false),
            [ROLE_B] = new(6, false, false),
            [TOO_HIGH] = new(BOT_HIERARCHY, false, false),
            [MANAGED] = new(1, true, false),
            [EVERYONE] = new(0, false, true)
        };
        var guild = new FakeGuild(new GuildPermissions(manageRoles: true), topRoleId: null, roles, new());
        var noPerms = new FakeGuild(new GuildPermissions(viewChannel: true), topRoleId: null, roles, new());

        static SetSelfRoleGroupRequest Group(int number, string? name, string? required, params (string? Id, int Level)[] ids)
            => new(number, name, number != 0, required, ids.Select(static x => new SetSelfRoleRequest(x.Id, x.Level)).ToArray());

        (FakeGuild Guild, SetSelfRoleGroupRequest?[] Groups, ulong[] Saved, object? Error)[] cases =
        [
            (guild, [], [], null),
            (guild, [Group(1, " Colors ", "13", ("11", 0), ("10", 5)), Group(0, null, null)], [], null),
            (guild, Enumerable.Range(0, 51).Select(static i => Group(i, null, null)).ToArray(), [], ApiErrors.LimitReached),
            (guild, [null], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null), Group(1, null, null)], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("10", 0)), Group(2, null, null, ("10", 0))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, "  ", null)], [], ApiErrors.InvalidValue),
            (guild, [Group(1, new string('a', 101), null)], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("x", 0))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("10", -1))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("10", ApiLimits.MAX_XP_LEVEL + 1))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("13", 0))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, null, ("14", 0))], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, "14")], [], ApiErrors.InvalidValue),
            (guild, [Group(1, null, "99")], [], ApiErrors.RoleNotFound),
            (guild, [Group(1, null, null, ("99", 0))], [], ApiErrors.RoleNotFound),
            (guild, [Group(1, null, null, ("12", 0))], [], ApiErrors.MissingPermissions),
            (guild, [Group(1, null, null, ("12", 0))], [TOO_HIGH], null),
            (noPerms, [Group(1, null, null, ("10", 0))], [], ApiErrors.MissingPermissions),
            (noPerms, [Group(1, null, null, ("10", 0))], [ROLE_A], null)
        ];
        for (var i = 0; i < cases.Length; i++)
        {
            var (g, groups, saved, error) = cases[i];
            Assert.That(SelfRoleEndpoints.Check(g, new(false, groups), saved.ToHashSet(), false, out _), Is.SameAs(error), $"case {i}");
        }

        Assert.That(SelfRoleEndpoints.Check(guild, new(true, []), new HashSet<ulong>(), false, out _), Is.SameAs(ApiErrors.MissingPermissions));
        Assert.That(SelfRoleEndpoints.Check(guild, new(true, []), new HashSet<ulong>(), true, out _), Is.Null);

        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(1);
        var sar = new SelfAssignedRolesService(_db, Substitute.For<DiscordSocketClient>(), creds);
        await sar.AddAsync(OTHER_GUILD, ROLE_A, 1);
        await sar.AddAsync(GUILD, TOO_HIGH, 7);

        SelfRoleEndpoints.Check(guild, new(false, cases[1].Groups), new HashSet<ulong>(), false, out var parsed);
        const string expected = """{"autoDelete":true,"maxGroups":50,"groups":[{"number":0,"name":null,"exclusive":false,"requiredRoleId":null,"roles":[]},{"number":1,"name":"Colors","exclusive":true,"requiredRoleId":"13","roles":[{"roleId":"11","level":0},{"roleId":"10","level":5}]}]}""";
        for (var i = 0; i < 2; i++)
        {
            await sar.ReplaceAsync(GUILD, true, parsed);
            var json = System.Text.Json.JsonSerializer.Serialize(await SelfRoleEndpoints.ReadAsync(GUILD, sar), ApiJsonContext.Default.SelfRolesDto);
            Assert.That(json, Is.EqualTo(expected));
        }

        // ReadAsync takes autoDelete from the cache, so the row needs its own check.
        await using (var ctx = _db.GetDbContext())
            Assert.That(await ctx.GetTable<SarAutoDelete>().CountAsyncLinqToDB(x => x.GuildId == GUILD), Is.EqualTo(1));

        await sar.AddAsync(GUILD, TOO_HIGH, 0);
        Assert.That((await SelfRoleEndpoints.ReadAsync(GUILD, sar)).Groups[0].Roles, Is.EqualTo(new[] { new SelfRoleDto("12", 0) }));

        await sar.ReplaceAsync(GUILD, false, []);
        var cleared = await SelfRoleEndpoints.ReadAsync(GUILD, sar);
        Assert.That((cleared.AutoDelete, cleared.Groups.Count), Is.EqualTo((false, 0)));
        Assert.That((await SelfRoleEndpoints.ReadAsync(OTHER_GUILD, sar)).Groups.Single().Roles, Is.EqualTo(new[] { new SelfRoleDto("10", 0) }));
    }

    [Test]
    public async Task Activity_KeepsCountsAcrossARestartByDayAndHour()
    {
        var time = new FakeTimeProvider(_start);
        var svc = new GuildActivityService(DbPath, time);
        for (var i = 0; i < 3; i++)
            svc.Record(ActivityKind.Command, GUILD, "xp");
        svc.Record(ActivityKind.Error, GUILD);
        svc.Record(ActivityKind.Join, GUILD);
        svc.Record(ActivityKind.Leave, GUILD);
        svc.Record(ActivityKind.Command, OTHER_GUILD, "xp");

        var before = await ReadAsync(svc, GuildActivityService.RETENTION_DAYS);
        await svc.StopAsync();

        svc = new GuildActivityService(DbPath, time);
        var after = await ReadAsync(svc, ActivityEndpoints.DEFAULT_DAYS);

        foreach (var dto in new[] { before, after })
        {
            var today = dto.Days[^1];
            Assert.That(today.Date, Is.EqualTo(new DateOnly(2026, 10, 14)));
            Assert.That((today.Commands, today.Errors, today.Joins, today.Leaves), Is.EqualTo((3L, 1L, 1L, 1L)));
            Assert.That(dto.Since, Is.EqualTo(new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(dto.Hours, Has.Count.EqualTo(24));
            Assert.That(dto.Hours[10], Is.EqualTo(3));
            Assert.That(dto.Hours.Sum(), Is.EqualTo(3));
            Assert.That(dto.TopCommands, Is.EqualTo(new[] { new TopCommandDto("xp", 3) }));
        }

        Assert.That(before.Days, Has.Count.EqualTo(GuildActivityService.RETENTION_DAYS));
        Assert.That(after.Days, Has.Count.EqualTo(ActivityEndpoints.DEFAULT_DAYS));
        Assert.That(after.Days[0].Date, Is.EqualTo(new DateOnly(2026, 10, 8)));

        time.Advance(TimeSpan.FromDays(1));
        svc.Record(ActivityKind.Command, GUILD, "xp");
        var nextDay = await ReadAsync(svc, ActivityEndpoints.DEFAULT_DAYS);
        Assert.That(nextDay.Days.Select(static d => d.Commands).TakeLast(2), Is.EqualTo(new[] { 3L, 1L }));
        Assert.That(nextDay.TopCommands, Is.EqualTo(new[] { new TopCommandDto("xp", 4) }));
        await svc.StopAsync();

        svc = new GuildActivityService(DbPath, time);
        var empty = await ReadAsync(svc, ActivityEndpoints.DEFAULT_DAYS, 99);
        await svc.StopAsync();
        Assert.That(await svc.ReadAsync(GUILD, ActivityEndpoints.DEFAULT_DAYS, CancellationToken.None), Is.Null);
        Assert.That(empty.Since, Is.Null);
        Assert.That(empty.Days.Select(static d => d.Commands), Is.All.Zero);
        Assert.That(empty.TopCommands, Is.Empty);
    }

    [Test]
    public async Task Activity_KeepsTheMostUsedCommandsUnderTheCapAndRanksTiesByName()
    {
        var time = new FakeTimeProvider(_start);
        var svc = new GuildActivityService(DbPath, time);
        var runs = new Dictionary<string, int> { ["zz"] = 5, ["aa"] = 5, ["mm"] = 4, ["kk"] = 3, ["jj"] = 3 };
        for (var i = 0; i < ActivityStore.MAX_COMMANDS_PER_DAY + 10; i++)
            runs[$"n{i:00}"] = 1;

        foreach (var (name, count) in runs)
        {
            for (var i = 0; i < count; i++)
                svc.Record(ActivityKind.Command, GUILD, name);
        }

        await svc.StopAsync();
        svc = new GuildActivityService(DbPath, time);
        var dto = await ReadAsync(svc, ActivityEndpoints.DEFAULT_DAYS);
        await svc.StopAsync();

        Assert.That(dto.Days[^1].Commands, Is.EqualTo(runs.Values.Sum()));
        Assert.That(dto.TopCommands, Is.EqualTo(new[]
        {
            new TopCommandDto("aa", 5), new TopCommandDto("zz", 5), new TopCommandDto("mm", 4),
            new TopCommandDto("jj", 3), new TopCommandDto("kk", 3)
        }));
        Assert.That(Scalar("SELECT COUNT(*) FROM command_runs"), Is.EqualTo(ActivityStore.MAX_COMMANDS_PER_DAY));
    }

    [Test]
    public async Task Activity_DeletesOldDaysAndReplacesABrokenFile()
    {
        await File.WriteAllTextAsync(DbPath, "not a database");
        var time = new FakeTimeProvider(_start);
        var svc = new GuildActivityService(DbPath, time);
        Assert.That(File.Exists(DbPath + ActivityStore.BROKEN_SUFFIX), Is.True);

        svc.Record(ActivityKind.Command, GUILD, "xp");
        await svc.StopAsync();

        time.Advance(TimeSpan.FromDays(GuildActivityService.RETENTION_DAYS));
        svc = new GuildActivityService(DbPath, time);
        var beforeWrite = await ReadAsync(svc, GuildActivityService.RETENTION_DAYS);
        svc.Record(ActivityKind.Join, GUILD);
        await svc.StopAsync();

        svc = new GuildActivityService(DbPath, time);
        var dto = await ReadAsync(svc, GuildActivityService.RETENTION_DAYS);
        await svc.StopAsync();

        Assert.That(beforeWrite.Since, Is.Null);
        Assert.That(beforeWrite.TopCommands, Is.Empty);
        Assert.That(dto.Since, Is.EqualTo(new DateTime(2026, 11, 13, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(dto.Days.Sum(static d => d.Commands), Is.Zero);
        Assert.That(dto.Days[^1].Joins, Is.EqualTo(1));
        Assert.That(Scalar("SELECT COUNT(*) FROM hourly"), Is.EqualTo(1));
        Assert.That(Scalar("SELECT COUNT(*) FROM command_runs"), Is.Zero);

        Assert.That(new[] { null, "7", "30", "14", "+7", " 7", "" }.Select(ActivityEndpoints.ParseDays),
            Is.EqualTo(new int?[] { 7, 7, 30, null, null, null, null }));
    }

    private string DbPath
        => Path.Combine(_dir, "activity.db");

    private static async Task<GuildActivityDto> ReadAsync(GuildActivityService svc, int days, ulong guildId = GUILD)
    {
        var report = await svc.ReadAsync(guildId, days, CancellationToken.None);
        Assert.That(report, Is.Not.Null);
        return ActivityEndpoints.ToDto(report!, new long[days]);
    }

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private readonly struct FakeGuild(
        GuildPermissions perms,
        ulong? topRoleId,
        Dictionary<ulong, HealthRole> roles,
        Dictionary<ulong, ChannelPermissions> channels) : IHealthGuild
    {
        public GuildPermissions BotPermissions
            => perms;

        public int BotHierarchy
            => BOT_HIERARCHY;

        public ulong? BotTopRoleId
            => topRoleId;

        public HealthRole? GetRole(ulong roleId)
            => roles.TryGetValue(roleId, out var role) ? role : null;

        public ChannelPermissions? GetChannelPermissions(ulong channelId)
            => channels.TryGetValue(channelId, out var p) ? p : null;
    }
}
