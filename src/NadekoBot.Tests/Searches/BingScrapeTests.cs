#nullable enable
using System.Linq;
using NadekoBot.Modules.Searches.Bing;
using NUnit.Framework;

namespace NadekoBot.Tests.Searches;

public class BingScrapeTests
{
    [Test]
    public void WebEntries_DecodeBingRedirect_LimitToHttpLinks_AndKeepTitleAndSnippet()
    {
        const string html = """
            <ol id="b_results">
              <li class="b_algo" data-id iid=SERP.5345>
                <div class="b_tpcn"><a class="tilk" aria-label="wikipedia.org" href="https://www.bing.com/ck/a?!&amp;&amp;p=abc&amp;u=a1aHR0cHM6Ly9lbi53aWtpcGVkaWEub3JnL3dpa2kvQ2F0&amp;ntb=1">wikipedia.org</a></div>
                <h2><a target="_blank" href="https://www.bing.com/ck/a?!&amp;&amp;p=abc&amp;u=a1aHR0cHM6Ly9lbi53aWtpcGVkaWEub3JnL3dpa2kvQ2F0&amp;ntb=1" h="ID=SERP,5131.2"><strong>Cat</strong> - Wikipedia</a></h2>
                <div class="b_caption"><p class="b_lineclamp2">The <strong>cat</strong> (Felis catus) is a small domesticated mammal.<a class="b_algoReadMore" target="_blank" href="https://www.bing.com/ck/a?!&amp;p=abc&amp;u=a1aHR0cHM6Ly9lbi53aWtpcGVkaWEub3JnL3dpa2kvQ2F0&amp;ntb=1">Read more</a></p></div>
              </li>
              <li class="b_algo" data-id iid=SERP.5346>
                <div class="b_tpcn"><a class="tilk" href="https://example.com">example.com</a></div>
                <div class="b_caption"><p>This result has no heading link.</p></div>
              </li>
              <li class="b_algo" data-id iid=SERP.5347>
                <h2><a target="_blank" href="https://www.bing.com/ck/a?!&amp;p=abc&amp;u=a1amF2YXNjcmlwdDphbGVydCgxKQ==&amp;ntb=1">Bad scheme</a></h2>
                <div class="b_caption"><p>Not http.</p></div>
              </li>
              <li class="b_algo" data-id iid=SERP.5348>
                <h2><a href="https://example.com/page?a=1&amp;b=2">Direct link</a></h2>
                <div class="b_caption"><p>Direct &amp; kept.</p></div>
              </li>
            </ol>
            """;

        var entries = BingScrapeService.ParseWebEntries(html);

        Assert.That(entries.Select(static e => (e.Title, e.Url, e.Description)), Is.EqualTo(new[]
        {
            ("Cat - Wikipedia", "https://en.wikipedia.org/wiki/Cat", "The cat (Felis catus) is a small domesticated mammal."),
            ("Direct link", "https://example.com/page?a=1&b=2", "Direct & kept."),
        }));
    }

    [Test]
    public void ImageEntries_ReadMurl_SkipBrokenJsonAndNonHttpLinks()
    {
        const string html = """
            <div class="imgpt">
              <a class="iusc" style="height:180px" m="{&quot;cid&quot;:&quot;1&quot;,&quot;turl&quot;:&quot;https://tse1.mm.bing.net/th?id=cat1&quot;,&quot;murl&quot;:&quot;https://th.bing.com/th/id/cat1.jpg&quot;,&quot;purl&quot;:&quot;https://example.com/cat&quot;,&quot;t&quot;:&quot;Cat - Wikipedia&quot;}"></a>
              <a class="iusc" m="{&quot;cid&quot;:&quot;2&quot;,&quot;murl&quot;:&quot;javascript:alert(1)&quot;}"></a>
              <a class="iusc" m="{&quot;cid&quot;:&quot;3&quot;,&quot;murl&quot;:&quot;not a url&quot;}"></a>
              <a class="iusc" m="{broken"></a>
              <a class="iusc" m="{&quot;cid&quot;:&quot;5&quot;,&quot;murl&quot;:&quot;https://example.com/second.png&quot;}"></a>
              <a class="iusc"></a>
            </div>
            """;

        var entries = BingScrapeService.ParseImageEntries(html);

        Assert.That(entries.Select(static e => e.Link),
            Is.EqualTo(new[] { "https://th.bing.com/th/id/cat1.jpg", "https://example.com/second.png" }));
        Assert.That(BingScrapeService.ParseImageEntries("""<a class="iusc" m="{broken"></a>"""), Is.Empty);
    }
}
