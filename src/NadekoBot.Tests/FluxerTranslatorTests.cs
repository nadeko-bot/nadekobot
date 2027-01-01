#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Discord.Net;
using Discord.Net.Rest;
using Microsoft.Extensions.Time.Testing;
using NadekoBot.Common.Fluxer;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class FluxerTranslatorTests
{
    private const ulong SERVER = 1500000000000000001;
    private const ulong CHANNEL = 1500000000000000002;
    private const ulong MESSAGE = 1500000000000000003;
    private const ulong LINKED_FLUXER = 1500000000000000004;
    private const ulong LINKED_DISCORD = 300000000000000004;
    private const ulong DISCORD_EMOJI = 1200000000000000005;
    private const string OLD_HASH = "0123456789abcdef0123456789abcdef";

    [Test]
    public void TextAndLinks_AreForThePlatformWhichShowsThem()
    {
        var links = new AccountLinks();
        links.Add(FluxerIdMap.PREFIX + LINKED_FLUXER, LINKED_DISCORD);
        FluxerLinks.Use(new(new("https://chat.test"), "https://chat.test/api/v1/", "wss://chat.test/gateway", "https://media.test",
            "https://static.test", "https://chat.test/join", "https://chat.test"), links);
        var ids = new FluxerIdMap("chat.test", links);

        var server = FluxerIdMap.PREFIX + SERVER;
        var channel = FluxerIdMap.PREFIX + CHANNEL;
        var message = FluxerIdMap.PREFIX + MESSAGE;

        (string Bot, string Fluxer)[] sent =
        [
            ($"<#{channel}> <@{LINKED_DISCORD}>", $"<#{CHANNEL}> <@{LINKED_FLUXER}>"),
            ($"[x](https://discord.com/channels/{server}/{channel}/{message})", $"[x](https://chat.test/channels/{SERVER}/{CHANNEL}/{MESSAGE})"),
            ($"https://discord.com/channels/@me/{channel}/{message}", $"https://chat.test/channels/@me/{CHANNEL}/{MESSAGE}"),
            ("https://discord.com/channels/1/2/3", "https://discord.com/channels/1/2/3"),
            ($"https://discordapp.com/oauth2/authorize?client_id={channel}&scope=bot", $"https://chat.test/oauth2/authorize?client_id={CHANNEL}&scope=bot"),
            ($"https://cdn.discordapp.com/icons/{server}/0badcafe.jpg", $"https://media.test/icons/{SERVER}/0badcafe.jpg"),
            ($"https://cdn.discordapp.com/avatars/{LINKED_DISCORD}/a_0badcafe.png?size=256", $"https://media.test/avatars/{LINKED_FLUXER}/a_0badcafe.png?size=256&animated=false"),
            ($"https://cdn.discordapp.com/guilds/{server}/users/{LINKED_DISCORD}/avatars/0badcafe.png", $"https://media.test/guilds/{SERVER}/users/{LINKED_FLUXER}/avatars/0badcafe.png"),
            ($"https://cdn.discordapp.com/avatars/{LINKED_DISCORD}/{OLD_HASH}.png", $"https://cdn.discordapp.com/avatars/{LINKED_DISCORD}/{OLD_HASH}.png"),
            ("https://cdn.discordapp.com/embed/avatars/3.png", "https://static.test/avatars/3.png"),
            ($"https://cdn.discordapp.com/emojis/{message}.gif", $"https://media.test/emojis/{MESSAGE}.gif?animated=true"),
            ($"<a:own:{message}> <:bass:{DISCORD_EMOJI}> <:other:{DISCORD_EMOJI}>", $"<a:own:{MESSAGE}> 🐟 :other:")
        ];
        foreach (var (bot, fluxer) in sent)
            Assert.That(ids.TextToFluxer(bot), Is.EqualTo(fluxer));

        var embed = JsonNode.Parse($$$"""{"footer":{"icon_url":"https://cdn.discordapp.com/icons/{{{server}}}/0badcafe.jpg"}}""")!;
        new FluxerJson(ids).ToFluxer(embed);
        Assert.That((string?)embed["footer"]!["icon_url"], Is.EqualTo($"https://media.test/icons/{SERVER}/0badcafe.jpg"));

        // Only a link to the own server has ids of Fluxer.
        Assert.That(ids.TextToBot($"https://chat.test/channels/{SERVER}/{CHANNEL}/{MESSAGE}"),
            Is.EqualTo($"https://chat.test/channels/{server}/{channel}/{message}"));
        Assert.That(ids.TextToBot($"https://other.test/{SERVER}"), Is.EqualTo($"https://other.test/{SERVER}"));

        // The bot repeats what a member writes, and this must not show the Fluxer account of a linked member.
        foreach (var typed in new[] { $"https://other.test/{LINKED_DISCORD}", $"https://cdn.discordapp.com/avatars/{LINKED_DISCORD}/0badcafe.png", $"https://cdn.discordapp.com/x;{LINKED_DISCORD}" })
            Assert.That(string.Join(' ', ids.TextToBot(typed).Split(';').Select(ids.TextToFluxer)), Does.Not.Contain($"{LINKED_FLUXER}"));

        var named = JsonNode.Parse($$"""{"nick":"{{LINKED_DISCORD}}"}""")!;
        new FluxerJson(ids).ToBot(named);
        Assert.That(ids.TextToFluxer((string)named["nick"]!), Is.EqualTo($"{LINKED_DISCORD}"));

        // Discord.Net also reads numbers, names in capital letters and events without an op. No form of an id stays without the prefix.
        var forged = $$"""{"id":{{SERVER}},"Guild_Id":"{{SERVER}}","user":{"ID":{{SERVER}},"id":"{{SERVER}}"},"attachments":[{"id":1}]}""";
        var translated = JsonNode.Parse(forged)!;
        new FluxerJson(ids).ToBot(translated);
        Assert.That(FluxerJson.Write(translated), Does.StartWith($$"""{"id":"{{server}}","user":{"id":"{{server}}""").And.Contain("\"id\":1").And.Not.Contain($"{SERVER}"));

        var events = new FluxerEvents(new FluxerJson(ids));
        foreach (var start in new[] { "", "\"op\":10,\"OP\":0,", "\"op\":0," })
            Assert.That(events.ToBot($$"""{{{start}}"t":"CHANNEL_DELETE","D":{{forged}}}""")[0], Does.Not.Contain($"{SERVER}"));
        Assert.That(events.ToBot($$"""{"t":"CHANNEL_DELETE","d":{{forged}}}""")[0], Does.Contain($"{server}").And.Not.Contain($"{SERVER}"));

        Assert.That(FluxerLinks.GetAvatarUrl(LINKED_DISCORD, "0badcafe"), Does.StartWith($"https://media.test/avatars/{LINKED_FLUXER}/0badcafe.png"));
        Assert.That(FluxerLinks.GetAvatarUrl(LINKED_DISCORD, OLD_HASH), Is.Null);
        Assert.That(FluxerLinks.GetAvatarUrl(LINKED_DISCORD, null), Is.Null);
        Assert.That(FluxerLinks.GetAvatarUrl(message, null), Is.EqualTo($"https://static.test/avatars/{MESSAGE % 6}.png"));

        // The name of an uploaded file is the same in the body and in the part with the file.
        var body = JsonNode.Parse($$$"""{"attachments":[{"id":0,"filename":"{{{server}}}_{{{LINKED_DISCORD}}}_xp.png"}],"embeds":[{"image":{"url":"attachment://{{{server}}}_{{{LINKED_DISCORD}}}_xp.png"}}]}""")!;
        new FluxerJson(ids).ToFluxer(body);
        Assert.That((string?)body["attachments"]![0]!["filename"], Is.EqualTo($"{SERVER}_{LINKED_FLUXER}_xp.png"));
        Assert.That((string?)body["embeds"]![0]!["image"]!["url"], Is.EqualTo($"attachment://{SERVER}_{LINKED_FLUXER}_xp.png"));

        Assert.That(FluxerLinks.GetInviteUrl(server, "abc"), Is.EqualTo("https://chat.test/join/abc"));
        Assert.That(FluxerLinks.GetInviteUrl(5, "abc"), Is.EqualTo("https://discord.gg/abc"));
        foreach (var invite in new[] { "discord.gg/abc", "FLUXER.gg/abc", "https://web.fluxer.app/invite/abc", "chat.test/join/abc", "chat.test/invite/abc" })
        {
            Assert.That(FluxerLinks.HasInvite(invite, server), Is.True, invite);
            Assert.That(FluxerLinks.HasInvite(invite, 5), Is.EqualTo(invite.StartsWith("discord", StringComparison.Ordinal)), invite);
        }

        Assert.That(FluxerLinks.HasInvite("https://fluxer.com/channels/1 and chat.test/channels/2", server), Is.False);
        Assert.That(FluxerLinks.GetFileUrl($"https://cdn.discordapp.com/emojis/{message}.png"), Is.EqualTo($"https://media.test/emojis/{MESSAGE}.png"));
        Assert.That(FluxerLinks.GetFileUrl($"https://cdn.discordapp.com/emojis/{DISCORD_EMOJI}.png"), Is.EqualTo($"https://cdn.discordapp.com/emojis/{DISCORD_EMOJI}.png"));
    }

    [Test]
    public async Task RequestsAndEvents_HaveTheFormOfTheOtherSide()
    {
        var ids = new FluxerIdMap("chat.test", new());
        var json = new FluxerJson(ids);
        var server = new FakeServer();
        using var rest = new FluxerRestClient(server, ids, json);
        var guild = FluxerIdMap.PREFIX + SERVER;
        var channel = FluxerIdMap.PREFIX + CHANNEL;
        var message = FluxerIdMap.PREFIX + MESSAGE;

        Task<RestResponse> Send(string method, string path, string body)
            => rest.SendAsync(method, path, body, CancellationToken.None);

        void ExpectRequests(params string[] expected)
        {
            Assert.That(server.Requests, Is.EqualTo(expected));
            server.Requests.Clear();
        }

        await Send("POST", $"channels/{channel}/messages/bulk-delete", $$"""{"messages":["{{message}}"]}""");
        ExpectRequests($$"""POST channels/{{CHANNEL}}/messages/bulk-delete {"messages":["{{MESSAGE}}"]}""");

        // A cut emoji, a change which only takes the buttons away, and the pictures which a server has already.
        await Send("POST", $"channels/{channel}/messages", "{\"content\":\"a\uD83D\"}");
        await Send("PATCH", $"channels/{channel}/messages/{message}", """{"components":[]}""");
        await Send("PATCH", $"guilds/{guild}", """{"icon":"data:image/png;base64,AA==","banner":"0badcafe"}""");
        ExpectRequests($$"""POST channels/{{CHANNEL}}/messages {"content":"a%"}""".Replace("%", "\uFFFD"),
            $"GET channels/{CHANNEL}/messages/{MESSAGE}",
            $$"""PATCH guilds/{{SERVER}} {"icon":"data:image/png;base64,AA=="}""");

        server.Answer = path => path.Contains("%EF%B8%8F", StringComparison.Ordinal) ? (400, "{}") : (204, "");
        var reaction = await rest.SendAsync("PUT", $"channels/{channel}/messages/{message}/reactions/%E2%AD%90%EF%B8%8F/@me", CancellationToken.None);
        Assert.That(reaction.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        server.Requests.Clear();

        server.Answer = _ => (200, $$"""[{"id":"5","name":"no"},{"id":"{{MESSAGE}}","name":"yes"}]""");
        var role = await rest.SendAsync("GET", $"guilds/{guild}/roles/{message}", CancellationToken.None);
        Assert.That((string?)JsonNode.Parse(role.Stream)!["name"], Is.EqualTo("yes"));

        server.Answer = _ => (200, $$"""{"members":[{"user_id":"{{MESSAGE}}","username":"n","role_ids":["{{CHANNEL}}"],"is_bot":false,"joined_at":0}]}""");
        var found = await rest.SendAsync("GET", $"guilds/{guild}/members/search?limit=5&query=a%20b", CancellationToken.None);
        var member = JsonNode.Parse(found.Stream)![0]!;
        Assert.That((string?)member["user"]!["id"], Is.EqualTo(message.ToString()));
        Assert.That((string?)member["roles"]![0], Is.EqualTo(channel.ToString()));
        ExpectRequests($"GET guilds/{SERVER}/roles", $$"""POST guilds/{{SERVER}}/members-search {"query":"a b","limit":5}""");

        // A reply with a file to a deleted message becomes a normal message.
        server.Answer = path => server.Requests.Count == 1 ? (404, """{"code":"UNKNOWN_MESSAGE"}""") : (200, "{}");
        var sent = await rest.SendAsync("POST",
            $"channels/{channel}/messages",
            new Dictionary<string, object>
            {
                ["payload_json"] = $$$"""{"message_reference":{"message_id":"{{{message}}}","fail_if_not_exists":false}}""",
                ["files[0]"] = CreateFilePart($"{guild}_xp.png")
            },
            CancellationToken.None);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(server.Requests[1], Does.EndWith(" {}"));
        Assert.That(server.FileNames, Is.EqualTo(new[] { $"{SERVER}_xp.png", $"{SERVER}_xp.png" }));

        // Fluxer reads the spoiler mark of a file from a flag.
        server.Requests.Clear();
        server.Answer = static _ => (200, "{}");
        await Send("POST", $"channels/{channel}/messages", """{"attachments":[{"id":0,"filename":"SPOILER_a.png"},{"id":1,"filename":"b.png"}]}""");
        ExpectRequests($$"""POST channels/{{CHANNEL}}/messages {"attachments":[{"id":"0","filename":"SPOILER_a.png","flags":8},{"id":"1","filename":"b.png"}]}""");

        // Only a request which needs the banner reads the profile.
        server.Answer = static path => path.EndsWith("/profile", StringComparison.Ordinal)
            ? (200, """{"user":{"id":"5","username":"n"},"user_profile":{"banner":"0badcafe"}}""")
            : (200, """{"id":"5","username":"n"}""");
        var withBanner = await rest.SendAsync("GET", $"users/{message}", CancellationToken.None, reason: FluxerRestClient.WITH_BANNER);
        Assert.That((string?)JsonNode.Parse(withBanner.Stream)!["banner"], Is.EqualTo("0badcafe"));
        await rest.SendAsync("GET", $"users/{message}", CancellationToken.None);
        ExpectRequests($"GET users/{MESSAGE}/profile", $"GET users/{MESSAGE}");

        // Fluxer answers 200 when it drops the bio or the banner.
        var savedBio = "null";
        server.Answer = path => path.Contains("/profile", StringComparison.Ordinal)
            ? (200, $$$"""{"guild_member_profile":{"bio":{{{savedBio}}}}}""")
            : (200, """{"user":{"id":"5"},"banner":null}""");
        async Task<HttpStatusCode> ChangeProfileAsync(string body)
            => (await Send("PATCH", $"guilds/{guild}/members/@me", body)).StatusCode;

        Assert.That(await ChangeProfileAsync("""{"bio":"a b"}"""), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await ChangeProfileAsync("""{"banner":"data:image/png;base64,AA=="}"""), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await ChangeProfileAsync("""{"bio":null,"banner":null,"nick":"n"}"""), Is.EqualTo(HttpStatusCode.OK));
        savedBio = "\"a  b\"";
        Assert.That(await ChangeProfileAsync("""{"bio":"a b "}"""), Is.EqualTo(HttpStatusCode.OK));
        savedBio = "\"old\"";
        Assert.That(await ChangeProfileAsync("""{"bio":"a b"}"""), Is.EqualTo(HttpStatusCode.BadRequest));

        server.Answer = _ => (400, """{"code":"TWO_FACTOR_REQUIRED","message":"x"}""");
        Assert.That((await Send("PATCH", $"channels/{channel}", "{}")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        async Task<bool> NeedsTwoFactorAsync()
        {
            var command = FluxerCommand.Start();
            await Send("PATCH", $"channels/{channel}", "{}");
            command.End();
            Assert.That(FluxerCommand.Current, Is.Null);
            return command.NeedsTwoFactor;
        }

        Assert.That(await NeedsTwoFactorAsync(), Is.True);
        Assert.That(FluxerCommand.Current, Is.Null);

        await ExpectQueuesAsync(rest, server, $"channels/{channel}/messages/{message}");

        // A bucket goes only when nobody uses it and its pause is over, and then nobody can enter it.
        var bucket = new FluxerRestClient.Bucket { FreeAt = 10 };
        Assert.That(bucket.TryEnter(isCommand: false, 1), Is.True);
        Assert.That(bucket.TryEnter(isCommand: false, 1), Is.False);
        Assert.That(bucket.TryEnter(isCommand: true, 1), Is.True);
        bucket.Leave(isCommand: true);
        Assert.That(bucket.TryRetire(20), Is.False);
        bucket.Leave(isCommand: false);
        Assert.That(bucket.TryRetire(5), Is.False);
        Assert.That(bucket.TryRetire(20), Is.True);
        Assert.That(bucket.TryEnter(isCommand: false, 1), Is.Null);

        var time = new FakeTimeProvider();
        var events = new FluxerEvents(json, time);

        // Fluxer acts as one more shard of the bot, and must not see the number.
        const string identify = """{"op":2,"d":{"token":"t","shard":[1,2],"intents":1,"properties":{}}}""";
        var sentIdentify = events.ToFluxer(identify, out _);
        Assert.That(JsonNode.Parse(sentIdentify)!["d"]!["shard"], Is.Null);
        Assert.That((string?)JsonNode.Parse(sentIdentify)!["d"]!["token"], Is.EqualTo("t"));
        events.ForgetSession();
        Assert.That(events.ToFluxer("""{"op":6,"d":{"token":"t","session_id":"s","seq":1}}""", out _), Is.EqualTo(sentIdentify));

        JsonNode[] Receive(string type, string data)
            => events.ToBot($$"""{"op":0,"s":1,"t":"{{type}}","d":{{data}}}""").Select(static x => JsonNode.Parse(x)!).ToArray();

        string Voice(string device, string? voiceChannel)
            => $$"""{"guild_id":"{{SERVER}}","user_id":"7","connection_id":"{{device}}","channel_id":{{voiceChannel ?? "null"}}}""";

        var states = string.Join(',', Voice("a", "\"1\""), Voice("b", "\"1\""));
        var created = Receive("GUILD_CREATE",
            $$$"""
               {"id":"{{{SERVER}}}","owner_id":"7","verification_level":0,"features":["BANNER"],
                "channels":[{"id":"1","type":0},{"id":"2","type":998},{"type":0}],"threads":[{"id":"3"}],
                "members":[{"user":{"id":"7"}},{}],"voice_states":[{{{states}}}]}
               """)[0]["d"]!;
        Assert.That(created["channels"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(created["threads"]!.AsArray(), Is.Empty);
        Assert.That(created["members"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(created["voice_states"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That((int?)created["premium_tier"], Is.EqualTo(2));

        // Each new role has position 1, and the older one is higher.
        Assert.That(FluxerJson.RolePosition(1, SERVER), Is.GreaterThan(FluxerJson.RolePosition(1, SERVER + (1UL << 40))));
        Assert.That(FluxerJson.RolePosition(2, SERVER + (1UL << 40)), Is.GreaterThan(FluxerJson.RolePosition(1, SERVER)));

        // The member is in voice until the last device leaves.
        Assert.That(Receive("VOICE_STATE_UPDATE", Voice("b", null))[0]["d"]!["channel_id"], Is.Not.Null);
        Assert.That(Receive("VOICE_STATE_UPDATE", Voice("a", null))[0]["d"]!["channel_id"], Is.Null);

        // The first message tells the name of a member who came without it.
        var named = Receive("MESSAGE_CREATE",
            """
            {"id":"9","channel_id":"1","guild_id":"8","author":{"id":"7","username":"n"},"mention_here":true,
             "message_snapshots":[{"content":"x","mentions":["7"]}],
             "poll":{"answers":[{"answer_id":1}],"results":{"is_finalized":false}}}
            """);
        Assert.That(named.Select(static x => (string?)x["t"]), Is.EqualTo(new[] { "GUILD_MEMBERS_CHUNK", "MESSAGE_CREATE" }));
        var msg = named[1]["d"]!;
        Assert.That((string?)msg["message_snapshots"]![0]!["message"]!["content"], Is.EqualTo("x"));
        Assert.That((int?)msg["poll"]!["answers"]![0]!["answer_id"], Is.EqualTo(1));
        Assert.That(msg["poll"]!["results"]!["answer_counts"]!.AsArray(), Is.Empty);
        Assert.That((bool?)msg["mention_everyone"], Is.True);

        // The bot counts a removed reaction only when it knows the member.
        var removed = Receive("MESSAGE_REACTION_REMOVE",
            """{"message_id":"9","channel_id":"1","guild_id":"8","user_id":"6","member":{"user":{"id":"6","username":"n"}}}""");
        Assert.That(removed.Select(static x => (string?)x["t"]), Is.EqualTo(new[] { "GUILD_MEMBERS_CHUNK", "MESSAGE_REACTION_REMOVE" }));
        Assert.That((string?)removed[0]["d"]!["members"]![0]!["user"]!["id"], Is.EqualTo((FluxerIdMap.PREFIX + 6).ToString()));

        void AddServer(int id, int members)
            => Receive("GUILD_CREATE", $$"""{"id":"{{id}}","member_count":{{members}}}""");

        // All requests of the next minute. Without an answer, the same one comes again only after that.
        string[] Requests()
        {
            var ids = new List<string>();
            for (var second = 0; second < 55; second++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                if (events.TakeMemberRequest() is { } request)
                    ids.Add((string)JsonNode.Parse(request)!["d"]!["guild_id"]!);
            }

            return ids.ToArray();
        }

        // The small servers come first. Too large are server 20 alone, and server 12 together with the others.
        Receive("READY", """{"user":{"id":"5"},"guilds":[]}""");
        for (var id = 12; id > 1; id--)
            AddServer(id, 9_980 + id);
        AddServer(1, 3);
        AddServer(20, 10_001);
        Assert.That(Requests(), Is.EqualTo(Enumerable.Range(1, 11).Select(static x => $"{x}")));
        Assert.That(events.MemberLists.IsKept(FluxerIdMap.PREFIX + 11), Is.True);
        Assert.That(events.MemberLists.IsKept(FluxerIdMap.PREFIX + 12), Is.False);

        // The bot can still ask for a large server, and a server has one open request.
        string Ask(int id)
            => events.ToFluxer($$$"""{"op":8,"d":{"guild_id":["{{{FluxerIdMap.PREFIX + (ulong)id}}}"],"query":"","limit":0}}""", out _);

        Receive("READY", """{"user":{"id":"5"},"guilds":[]}""");
        AddServer(1, 3);
        AddServer(20, 10_001);
        Assert.That((string?)JsonNode.Parse(Ask(20))!["d"]!["guild_id"], Is.EqualTo("20"));
        Assert.That(Requests(), Is.EqualTo(new[] { "1" }));
        Assert.That((Ask(1), Ask(20)), Is.EqualTo(("", "")));

        // A refused request and one of a lost connection come again, and a list which is complete does not.
        Receive("GUILD_MEMBERS_CHUNK", """{"guild_id":"1","members":[],"chunk_index":0,"chunk_count":1}""");
        Receive("RATE_LIMITED", """{"opcode":8,"retry_after":20,"meta":{"guild_id":"20"}}""");
        Assert.That(Requests(), Is.EqualTo(new[] { "20" }));
        events.MemberLists.Pause();
        Assert.That(Requests(), Is.Empty);
        Receive("RESUMED", "{}");
        Assert.That(Requests(), Is.EqualTo(new[] { "20" }));
    }

    // The deletes of a filter wait in a long line. A command waits for one of them at most, and its own line is short.
    private static async Task ExpectQueuesAsync(FluxerRestClient rest, FakeServer server, string path)
    {
        // Another message in the same channel, so both have one limit.
        var commandPath = $"{path[..path.LastIndexOf('/')]}/{FluxerIdMap.PREFIX + CHANNEL}";

        Task<RestResponse> Delete()
            => rest.SendAsync("DELETE", path, CancellationToken.None);

        async Task<RestResponse> DeleteInCommandAsync()
        {
            FluxerCommand.Start();
            return await rest.SendAsync("DELETE", commandPath, CancellationToken.None);
        }

        server.Answer = static _ => (204, "");
        server.Requests.Clear();
        server.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var filter = Enumerable.Range(0, 500).Select(_ => Delete()).ToArray();
        Assert.ThrowsAsync<HttpException>(Delete);

        var commands = Enumerable.Range(0, 20).Select(_ => DeleteInCommandAsync()).ToArray();
        Assert.ThrowsAsync<HttpException>(DeleteInCommandAsync);

        server.Gate.SetResult();
        await Task.WhenAll(filter.Concat(commands)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(server.Requests.FindIndex(static x => x.EndsWith($"/messages/{CHANNEL}", StringComparison.Ordinal)), Is.InRange(1, 2));
        Assert.That(server.Requests, Has.Count.EqualTo(520));
    }

    // Discord.Net keeps the type of a file part to itself.
    private static object CreateFilePart(string name)
        => Activator.CreateInstance(typeof(DefaultRestClientProvider).Assembly.GetType("Discord.Net.Rest.MultipartFile", true)!,
            new MemoryStream([1]),
            name,
            null)!;

    private sealed class FakeServer : IRestClient
    {
        public List<string> FileNames { get; } = [];
        public List<string> Requests { get; } = [];
        public Func<string, (int Status, string Body)> Answer { get; set; } = static _ => (200, "{}");
        public TaskCompletionSource? Gate { get; set; }

        public void SetHeader(string key, string value) { }
        public void SetCancelToken(CancellationToken cancelToken) { }
        public void Dispose() { }

        public Task<RestResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false,
            string? reason = null, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
            => Respond($"{method} {endpoint}", endpoint);

        public Task<RestResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken, bool headerOnly = false,
            string? reason = null, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
            => Respond($"{method} {endpoint} {json}", endpoint);

        public Task<RestResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams,
            CancellationToken cancelToken, bool headerOnly = false, string? reason = null,
            IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
        {
            FileNames.AddRange(multipartParams.Values.Select(static x => x.GetType().GetProperty("Filename")?.GetValue(x) as string).OfType<string>());
            return Respond($"{method} {endpoint} {multipartParams["payload_json"]}", endpoint);
        }

        private async Task<RestResponse> Respond(string request, string endpoint)
        {
            Requests.Add(request);
            if (Gate is { } gate)
                await gate.Task;

            var (status, body) = Answer(endpoint);
            return new((HttpStatusCode)status, [], new MemoryStream(Encoding.UTF8.GetBytes(body)));
        }
    }
}
