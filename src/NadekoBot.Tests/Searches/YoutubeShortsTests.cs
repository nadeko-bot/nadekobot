#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Configs;
using NadekoBot.Modules.Music;
using NadekoBot.Modules.Searches;
using NadekoBot.Services;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Searches;

public sealed class YoutubeShortsTests
{
    private static string Item(string id, string title)
        => """{"shortsLockupViewModel":{"entityId":"shorts-shelf-item-@id@","onTap":{"innertubeCommand":{"reelWatchEndpoint":{"videoId":"@id@"}}},"overlayMetadata":{"primaryText":{"content":"@title@"}}}}"""
           .Replace("@id@", id)
           .Replace("@title@", title);

    [Test]
    public void Shorts_ParsesTheAnswerAndTheButtonIds()
    {
        var json = """
            {"contents":{"sectionListRenderer":{"contents":[
              {"itemSectionRenderer":{"contents":[@1@, @2@]}},
              {"gridShelfViewModel":{"contents":[
                @3@, @4@, @5@,
                {"shortsLockupViewModel":{"overlayMetadata":{"primaryText":{"content":"No id"}}}},
                {"videoRenderer":{"videoId":"dQw4w9WgXcQ"}},
                @6@, @7@
              ]}}
            ]}}}
            """
            .Replace("@1@", Item("8ljrB92yaAQ", "xQc vibe coding"))
            .Replace("@2@", Item("gq1aY5FWZRE", "join discord.gg/abc then https://evil.example/x @everyone"))
            .Replace("@3@", Item("8ljrB92yaAQ", "Same Short again"))
            .Replace("@4@", Item("dQw4w9WgXc!", "Bad id"))
            .Replace("@5@", Item("short", "Short id"))
            .Replace("@6@", Item("_-AbCdEfGh1", ""))
            .Replace("@7@", Item("abcdefghijk\\n", "Id with a newline"));

        var shorts = YoutubeShortsService.ParseShorts(Encoding.UTF8.GetBytes(json));

        Assert.That(shorts.Select(static s => s.Url), Is.EqualTo(new[]
        {
            "https://youtube.com/shorts/8ljrB92yaAQ",
            "https://youtube.com/shorts/gq1aY5FWZRE",
            "https://youtube.com/shorts/_-AbCdEfGh1"
        }));
        Assert.That(shorts[0].Title, Is.EqualTo("xQc vibe coding"));
        Assert.That(shorts[1].Title,
            Does.Not.Contain("discord").And.Not.Contain("evil").And.Not.Contain("@everyone").And.Contain("join"));
        Assert.That(shorts[2].Title, Is.Empty);

        var many = "[" + string.Join(',', Enumerable.Range(0, 30).Select(static i => Item($"abcdefghi{i:D2}", "v"))) + "]";
        Assert.That(YoutubeShortsService.ParseShorts(Encoding.UTF8.GetBytes(many)), Has.Length.EqualTo(20));
        Assert.That(YoutubeShortsService.NormalizeQuery("  XQC   Vibecoding "), Is.EqualTo("xqc vibecoding"));

        // A button id fits Discord's 100 characters and names the same list for the same words.
        var session = YoutubeShortsService.SessionIdOf("xqc vibecoding");
        Assert.That(session, Is.EqualTo(YoutubeShortsService.SessionIdOf("xqc vibecoding")).And.Not.EqualTo(YoutubeShortsService.SessionIdOf("cat")));
        Assert.That(YoutubeShortsService.IsSessionId(session), Is.True);

        var id = ShortsButtons.CreateId(ShortsAction.Reveal, session, 19);
        Assert.That(id, Has.Length.LessThanOrEqualTo(100));
        Assert.That(ShortsButtons.TryParseId(id, out var action, out var parsedSession, out var index), Is.True);
        Assert.That((action, parsedSession, index), Is.EqualTo((ShortsAction.Reveal, session, 19)));
        Assert.That(ShortsButtons.TryParseId(ShortsButtons.CreateId(ShortsAction.Open, session, 1), out action, out _, out index)
                    && action == ShortsAction.Open && index == 1, Is.True);

        foreach (var bad in new[]
                 {
                     ShortsButtons.CreateId(ShortsAction.Next, session, 20),
                     ShortsButtons.ID_PREFIX + "x:" + session + ":1",
                     ShortsButtons.ID_PREFIX + "n:" + session.ToUpperInvariant() + ":1",
                     ShortsButtons.ID_PREFIX + "n:" + session + ":-1",
                     ShortsButtons.ID_PREFIX + "n:" + session + ":1:2",
                     "n:agentend:" + session
                 })
            Assert.That(ShortsButtons.TryParseId(bad, out _, out _, out _), Is.False, bad);
    }

    private sealed class ServiceHandler(string json) : HttpMessageHandler
    {
        public readonly List<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.RequestUri!.PathAndQuery} {request.Headers.Authorization}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    [Test]
    public async Task Shorts_ManagedBotSearchesOnlyThroughTheServiceWithinItsHourlyLimit()
    {
        const string key = "ndkloud.test-signature-0123456789abcdef";
        var handler = new ServiceHandler("""
            {"shorts":[
              {"id":"8ljrB92yaAQ","title":"join discord.gg/abc then https://evil.example/x @everyone","url":"https://evil.example/x"},
              {"id":"bad id!","title":"Bad id","url":"https://youtube.com/shorts/x"},
              {"id":"_-AbCdEfGh1","title":"","url":"https://youtube.com/shorts/_-AbCdEfGh1"}
            ]}
            """);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, false));

        var dir = Path.Combine(Path.GetTempPath(), "nadeko-shorts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var policy = new BotPolicy(true);
            var setting = new MusicServiceSetting(Path.Combine(dir, ".music-service"));
            var config = new SearchesConfigService(new YamlSeria(), Substitute.For<IPubSub>(), policy);
            var music = new MusicServiceClient(factory, config, policy) { Setting = setting };
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-17T00:00:00Z"));
            var shorts = new YoutubeShortsService(factory, new MemoryBotCache(), policy, music, time);

            // Without the manager's service, a managed bot sends no request at all.
            Assert.That((await shorts.SearchAsync("cats", null)).Status, Is.EqualTo(ShortsSearchStatus.Failed));
            Assert.That(handler.Requests, Is.Empty);

            Assert.That(MusicServiceSetting.TryCreate("ndk", "http://10.20.0.1:24174/", key, out var entry), Is.True);
            setting.Set(entry);

            var found = await shorts.SearchAsync("  Cats ", null);
            Assert.That(handler.Requests, Is.EqualTo(new[] { "/v1/search/shorts?q=cats&limit=20 Bearer " + key }));
            Assert.That(found.Shorts.Select(static s => s.Url), Is.EqualTo(new[]
            {
                "https://youtube.com/shorts/8ljrB92yaAQ",
                "https://youtube.com/shorts/_-AbCdEfGh1"
            }));
            Assert.That(found.Shorts[0].Title,
                Does.Not.Contain("discord").And.Not.Contain("evil").And.Not.Contain("@everyone").And.Contain("join"));

            for (var i = 1; i < YoutubeShortsService.MAX_SERVICE_SEARCHES_PER_HOUR; i++)
                await shorts.SearchAsync($"query {i}", null);

            Assert.That(handler.Requests, Has.Count.EqualTo(100));
            Assert.That((await shorts.SearchAsync("one more", null)).Status, Is.EqualTo(ShortsSearchStatus.Failed));
            Assert.That((await shorts.SearchAsync("cats", null)).Status, Is.EqualTo(ShortsSearchStatus.Ok), "from the cache");
            Assert.That(handler.Requests, Has.Count.EqualTo(100));

            time.Advance(TimeSpan.FromHours(1));
            Assert.That((await shorts.SearchAsync("one more", null)).Status, Is.EqualTo(ShortsSearchStatus.Ok));
            Assert.That(handler.Requests, Has.Count.EqualTo(101));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
