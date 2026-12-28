using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using NadekoBot.Common;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Utility.Common;
using NadekoBot.Modules.Utility.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Utility;

public class StreamRoleServiceTests
{
    private const ulong GUILD = 1;
    private const ulong USER = 5;

    private const ulong FROM_ROLE = 100;
    private const ulong STREAM_ROLE = 200;

    private TestDbService _db = null!;
    private StreamRoleService _svc = null!;
    private IGuild _guild = null!;

    [SetUp]
    public void Setup()
    {
        _db = new TestDbService();

        // the client of the test is shard 0 of 2
        var client = Substitute.For<DiscordSocketClient>();
        var creds = Substitute.For<IBotCreds>();
        creds.TotalShards.Returns(2);

        _svc = new StreamRoleService(client, _db, new ShardData(client, creds));
        _guild = Substitute.For<IGuild>();
        _guild.Id.Returns(GUILD);
    }

    [TearDown]
    public void TearDown()
        => _db.Dispose();

    [Test]
    public async Task Settings_ListActionsWork_AndAShardLoadsOnlyItsServers()
    {
        await using (var ctx = _db.GetDbContext())
        {
            var settings = new StreamRoleSettings { GuildId = GUILD };
            ctx.Add(settings);
            await ctx.SaveChangesAsync();

            for (var i = 0; i < 2; i++)
            {
                ctx.Add(new StreamRoleWhitelistedUser { StreamRoleSettingsId = settings.Id, UserId = USER, Username = "u" });
                ctx.Add(new StreamRoleBlacklistedUser { StreamRoleSettingsId = settings.Id, UserId = USER, Username = "u" });
            }

            await ctx.SaveChangesAsync();
        }

        foreach (var list in new[] { StreamRoleListType.Whitelist, StreamRoleListType.Blacklist })
        {
            Assert.That(await _svc.ApplyListAction(list, _guild, AddRemove.Add, USER, "u"), Is.False);
            Assert.That(await _svc.ApplyListAction(list, _guild, AddRemove.Rem, USER, "u"), Is.True);
            Assert.That(await _svc.ApplyListAction(list, _guild, AddRemove.Rem, USER, "u"), Is.False);
            Assert.That(await _svc.ApplyListAction(list, _guild, AddRemove.Add, USER, "u"), Is.True);
        }

        await using var check = _db.GetDbContext();
        Assert.That(check.Set<StreamRoleWhitelistedUser>().Count(x => x.UserId == USER), Is.EqualTo(1));
        Assert.That(check.Set<StreamRoleBlacklistedUser>().Count(x => x.UserId == USER), Is.EqualTo(1));

        // the shard of a server is (id >> 22) % shard count
        const ulong otherShardGuild = 1UL << 22;
        await _svc.ApplyListAction(StreamRoleListType.Blacklist, _guild, AddRemove.Add, USER + 1, "v");
        foreach (var row in new[] { GUILD, otherShardGuild })
        {
            var guild = Substitute.For<IGuild>();
            guild.Id.Returns(row);
            var fromRole = CreateRole(FROM_ROLE);
            fromRole.Guild.Returns(guild);
            await _svc.SetStreamRole(fromRole, CreateRole(STREAM_ROLE));
        }

        var loaded = await _svc.LoadSettingsAsync();

        Assert.That(loaded.Select(x => x.GuildId), Is.EqualTo(new[] { GUILD }));
        Assert.That(loaded[0].Whitelist.Select(x => x.UserId), Is.EqualTo(new[] { USER }));
        Assert.That(loaded[0].Blacklist.Select(x => x.UserId), Is.EquivalentTo(new[] { USER, USER + 1 }));

        await _svc.StopStreamRole(_guild);
        Assert.That(await _svc.LoadSettingsAsync(), Is.Empty);
    }

    [Test]
    public async Task Worker_QueuesAMemberOnce_LosesNobodyInARescan_AndStopsOnceAfterARefusal()
    {
        IActivity[] game = [new Game("Some Game")];
        IActivity[] stream = [new StreamingGame("My stream", "https://twitch.tv/me")];
        IActivity[] otherTitle = [new StreamingGame("Another title", "https://twitch.tv/me")];

        Assert.That(StreamRoleService.StreamChanged(game, stream), Is.True);
        Assert.That(StreamRoleService.StreamChanged(stream, game), Is.True);
        Assert.That(StreamRoleService.StreamChanged(null, stream), Is.True);
        Assert.That(StreamRoleService.StreamChanged(stream, otherTitle), Is.True);

        Assert.That(StreamRoleService.StreamChanged(stream, [new StreamingGame("My stream", "https://twitch.tv/me")]),
            Is.False);
        Assert.That(StreamRoleService.StreamChanged(game, [new Game("Other Game"), new Game("Third")]), Is.False);

        const ulong refusingGuild = 2;
        const ulong noPermissionGuild = 3;
        const int streamers = StreamRoleWorker.LANE_CAPACITY + 50;

        var settings = new Dictionary<ulong, StreamRoleSettings>();
        foreach (var guildId in new[] { GUILD, refusingGuild, noPermissionGuild })
        {
            settings[guildId] = new()
            {
                GuildId = guildId,
                Enabled = true,
                FromRoleId = FROM_ROLE,
                AddRoleId = STREAM_ROLE,
                Keyword = "my"
            };
        }

        settings[GUILD].Whitelist.Add(new() { UserId = 1003 });
        settings[GUILD].Blacklist.Add(new() { UserId = 1004 });

        var members = Enumerable.Range(1, streamers).Select(i => new Member((ulong)i, stream, FROM_ROLE)).ToList();
        var stoppedStreaming = new Member(1001, game, FROM_ROLE, STREAM_ROLE);
        var wrongKeyword = new Member(1002, otherTitle, FROM_ROLE, STREAM_ROLE);
        var whitelisted = new Member(1003, otherTitle, FROM_ROLE);
        var blacklisted = new Member(1004, stream, FROM_ROLE, STREAM_ROLE);
        var withoutFromRole = new Member(1005, stream, STREAM_ROLE);
        var bot = new Member(1006, game, FROM_ROLE, STREAM_ROLE) { IsBot = true };
        var alreadyRight = new Member(1007, stream, FROM_ROLE, STREAM_ROLE);
        members.AddRange([stoppedStreaming, wrongKeyword, whitelisted, blacklisted, withoutFromRole, bot, alreadyRight]);

        var refusing = Enumerable.Range(1, 5)
            .Select(i => new Member((ulong)i, stream, FROM_ROLE) { IsRefused = true })
            .ToList();
        var noPermission = new List<Member> { new(1, stream, FROM_ROLE) };

        var guilds = new Dictionary<ulong, IGuild>
        {
            [GUILD] = CreateGuild(GUILD, members, true),
            [refusingGuild] = CreateGuild(refusingGuild, refusing, true),
            [noPermissionGuild] = CreateGuild(noPermissionGuild, noPermission, false)
        };

        var stops = new List<ulong>();
        var worker = new StreamRoleWorker(id => guilds[id],
            id => settings[id],
            (id, _) =>
            {
                settings[id] = null;
                lock (stops)
                    stops.Add(id);

                return Task.CompletedTask;
            },
            TimeSpan.Zero);

        Assert.That(worker.TryQueueMember(GUILD, 1), Is.True);
        Assert.That(worker.TryQueueMember(GUILD, 1), Is.False);
        for (var i = 2; i <= StreamRoleWorker.LANE_CAPACITY; i++)
            Assert.That(worker.TryQueueMember(GUILD, (ulong)i), Is.True);

        Assert.That(worker.TryQueueMember(GUILD, streamers), Is.False, "the queue is full");

        foreach (var guildId in guilds.Keys)
        {
            worker.RequestRescan(guildId, StreamRoleRescan.FromRoleMembers);
            worker.RequestRescan(guildId, StreamRoleRescan.FromAndStreamRoleMembers);
        }

        using var cts = new CancellationTokenSource();
        var run = worker.RunAsync(cts.Token);

        // the last member of the walk changes last
        await WaitForAsync(() => !withoutFromRole.HasStreamRole && stops.Count > 0);

        Assert.That(members.Take(streamers).All(x => x.HasStreamRole && x.Calls == 1), Is.True);
        Assert.That(whitelisted.HasStreamRole, Is.True);
        Assert.That(new[] { stoppedStreaming, wrongKeyword, blacklisted }.Any(x => x.HasStreamRole), Is.False);
        Assert.That((bot.Calls, alreadyRight.Calls), Is.EqualTo((0, 0)));

        // the lane takes the second entry only after it handled the first one
        for (var i = 0; i < 3; i++)
            await WaitForAsync(() => worker.TryQueueMember(noPermissionGuild, 1));

        settings[GUILD] = null;
        worker.RequestCleanup(GUILD, STREAM_ROLE);
        await WaitForAsync(() => !members.Any(x => x.HasStreamRole));

        Assert.That(noPermission[0].Calls, Is.Zero);
        Assert.That(refusing.Sum(x => x.Calls), Is.EqualTo(1));
        Assert.That(stops, Is.EqualTo(new[] { refusingGuild }));

        await cts.CancelAsync();
        Assert.That(async () => await run, Throws.InstanceOf<OperationCanceledException>());
    }

    private static async Task WaitForAsync(Func<bool> isDone)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (isDone())
                return;

            await Task.Delay(10);
        }

        Assert.Fail("the worker did not finish in time");
    }

    private static IRole CreateRole(ulong id)
    {
        var role = Substitute.For<IRole>();
        role.Id.Returns(id);
        role.Position.Returns(1);
        return role;
    }

    private static IGuild CreateGuild(ulong id, List<Member> members, bool canManageRoles)
    {
        var self = Substitute.For<IGuildUser>();
        self.GuildPermissions.Returns(new GuildPermissions(manageRoles: canManageRoles));
        self.Hierarchy.Returns(2);

        var streamRole = CreateRole(STREAM_ROLE);
        var users = members.ToDictionary(x => x.Id, x => x.User);

        var guild = Substitute.For<IGuild>();
        guild.Id.Returns(id);
        guild.GetRole(STREAM_ROLE).Returns(streamRole);
        guild.GetCurrentUserAsync(CacheMode.CacheOnly).Returns(self);
        guild.GetUsersAsync(CacheMode.CacheOnly).Returns(users.Values.ToList());
        guild.GetUserAsync(Arg.Any<ulong>(), CacheMode.CacheOnly).Returns(x => users[x.Arg<ulong>()]);
        return guild;
    }

    private sealed class Member
    {
        private volatile ulong[] _roles;
        private int _calls;

        public ulong Id { get; }
        public IGuildUser User { get; } = Substitute.For<IGuildUser>();
        public bool IsBot { get; init; }
        public bool IsRefused { get; init; }

        public int Calls
            => Volatile.Read(ref _calls);

        public bool HasStreamRole
            => _roles.Contains(STREAM_ROLE);

        public Member(ulong id, IActivity[] activities, params ulong[] roles)
        {
            Id = id;
            _roles = roles;
            User.Id.Returns(id);
            User.IsBot.Returns(_ => IsBot);
            User.Activities.Returns(activities);
            User.RoleIds.Returns(_ => _roles);
            User.AddRoleAsync(STREAM_ROLE, Arg.Any<RequestOptions>()).Returns(_ => ChangeAsync([.. _roles, STREAM_ROLE]));
            User.RemoveRoleAsync(STREAM_ROLE, Arg.Any<RequestOptions>())
                .Returns(_ => ChangeAsync(_roles.Where(x => x != STREAM_ROLE).ToArray()));
        }

        private Task ChangeAsync(ulong[] roles)
        {
            Interlocked.Increment(ref _calls);
            if (IsRefused)
                return Task.FromException(new HttpException(HttpStatusCode.Forbidden, null!));

            _roles = roles;
            return Task.CompletedTask;
        }
    }
}
