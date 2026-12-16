#nullable enable
using System.Linq;
using NadekoBot.Modules.Searches;
using NUnit.Framework;

namespace NadekoBot.Tests.Searches;

public sealed class TikTokSearchTests
{
    private sealed record Entry(string Title, string Url) : ISearchResultEntry
    {
        public string DisplayUrl => Url;
        public string? Description => null;
    }

    [Test]
    public void ParseVideos_KeepsEachVideoOnceInTheWwwFormAndDropsLinksFromCaptions()
    {
        var entries = new ISearchResultEntry[]
        {
            new Entry("xQc is vibe coding | TikTok", "https://www.tiktok.com/@vlewl/video/7719648843754786070"),
            new Entry("Xqc | TikTok", "https://www.tiktok.com/discover/xqc?lang=en"),
            new Entry("vlewl (@vlewl) | TikTok", "https://www.tiktok.com/@vlewl"),
            new Entry("Clip", "https://m.tiktok.com/@clipitback/video/7717718152745880845?lang=en"),
            new Entry("Same video again", "https://tiktok.com/@vlewl/video/7719648843754786070/"),
            new Entry("Fake host", "https://nottiktok.com/@vlewl/video/7719648843754786071"),
            new Entry("Fake host", "https://www.tiktok.com.evil.example/@vlewl/video/7719648843754786072"),
            new Entry("join discord.gg/abc then https://evil.example/x @everyone", "https://www.tiktok.com/@a.b_c/video/7700000000000000001"),
        };

        var videos = TikTokSearchService.ParseVideos(entries);

        Assert.That(videos.Select(static v => v.Url), Is.EqualTo(new[]
        {
            "https://www.tiktok.com/@vlewl/video/7719648843754786070",
            "https://www.tiktok.com/@clipitback/video/7717718152745880845",
            "https://www.tiktok.com/@a.b_c/video/7700000000000000001"
        }));
        Assert.That(videos[0].Caption, Is.EqualTo("xQc is vibe coding"));
        Assert.That(videos[2].Caption,
            Does.Not.Contain("discord").And.Not.Contain("evil").And.Not.Contain("@everyone").And.Contain("join"));

        var many = Enumerable.Range(0, 30)
                             .Select(static i => new Entry("v", $"https://www.tiktok.com/@u{i}/video/{7700000000000000000 + i}"));
        Assert.That(TikTokSearchService.ParseVideos(many), Has.Length.EqualTo(20));
        Assert.That(TikTokSearchService.NormalizeQuery("  XQC   Vibecoding "), Is.EqualTo("xqc vibecoding"));
    }
}
