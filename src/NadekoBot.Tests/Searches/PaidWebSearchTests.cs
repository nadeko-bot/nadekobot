#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NadekoBot.Modules.Searches;
using NadekoBot.Modules.Searches.DeepSeek;
using NadekoBot.Modules.Searches.Exa;
using NadekoBot.Modules.Utility.AiAgent.Adapters;
using NadekoBot.Services;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests.Searches;

public class PaidWebSearchTests
{
    private const string QUERY = "secret words";
    private const string KEY = "sk-key";

    private sealed class FakeSearchHandler : HttpMessageHandler
    {
        public int Calls;
        public string? Url;
        public string? Authorization;
        public string RequestBody = string.Empty;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = string.Empty;
        public bool TimesOut;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (TimesOut)
                throw new TaskCanceledException();

            Url = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
        }
    }

    [Test]
    public async Task BothEngines_SendTheDocumentedRequest_MapTheResults_AndTellFailuresFromRefusedQueries()
    {
        using var handler = new FakeSearchHandler();
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, false));
        var creds = Substitute.For<IBotCreds>();
        var provider = Substitute.For<IBotCredsProvider>();
        provider.GetCreds().Returns(creds);

        var deepSeek = new DeepSeekSearchService(http, provider);
        var exa = new ExaSearchService(http, provider);

        foreach (var (engine, keyName) in new (ISearchService, string)[] { (deepSeek, "deepSeekApiKey"), (exa, "exaApiKey") })
        {
            var noKey = Assert.ThrowsAsync<WebSearchException>(async () => await engine.SearchAsync(QUERY));
            Assert.That(noKey!.Message, Does.Contain(keyName));
        }

        Assert.That(handler.Calls, Is.Zero, "no key sends no request");
        creds.DeepSeekApiKey.Returns($" {KEY}\n");
        creds.ExaApiKey.Returns(KEY);

        var longText = new string('a', 5000);
        handler.Body = $$"""
            {"type":"text","results":[
              {"title":"First","url":"https://a.com/x#1","snippet":"# short\n## [text](https://a.com/y) #1 C# [Test](int x)","summary":"the long summary","date":null},
              {"title":"![](https://b.com/i.png)","url":"https://b.com/#top","snippet":"## ![](https://b.com/i.png)","summary":"{{longText}}"},
              {"title":"No summary","url":"https://e.com/","snippet":"{{longText}}","summary":""},
              {"title":"No link","url":"javascript:alert(1)","snippet":"x","summary":"x"},
              null]}
            """;
        var found = (await deepSeek.SearchAsync(QUERY))!.Entries.ToArray();

        Assert.That((handler.Url, handler.Authorization), Is.EqualTo(("https://api.deepseek.com/v1/tools/search", $"Bearer {KEY}")));
        using (var request = JsonDocument.Parse(handler.RequestBody))
        {
            Assert.That(request.RootElement.GetProperty("query").GetString(), Is.EqualTo(QUERY));
            Assert.That(request.RootElement.GetProperty("type").GetString(), Is.EqualTo("text"));
            Assert.That(request.RootElement.GetProperty("count").GetInt32(), Is.EqualTo(10));
        }

        Assert.That(found, Has.Length.EqualTo(3));
        Assert.That(found.Take(2).Select(static x => (x.Title, x.Url, x.Description)),
            Is.EqualTo(new[] { ("First", "https://a.com/x", "short text #1 C# [Test](int x)"), ("https://b.com/#top", "https://b.com/#top", (string?)null) }));
        Assert.That(found[0].Excerpt, Is.EqualTo("the long summary"));
        Assert.That(found[1].Excerpt, Has.Length.EqualTo(800));
        Assert.That(found[2].Excerpt, Has.Length.EqualTo(800), "the snippet replaces a missing summary");

        var factory = Substitute.For<ISearchServiceFactory>();
        factory.GetSearchService().Returns(deepSeek);
        Assert.That(await new WebAiAdapter(factory, http).WebSearch(QUERY), Does.Contain("Snippet: the long summary"));

        handler.Body = $$"""{"results":[{"title":"Exa page","url":"https://c.com/","highlights":["one","{{longText}}"]},{"url":"https://d.com/"}]}""";
        found = (await exa.SearchAsync(QUERY))!.Entries.ToArray();

        Assert.That((handler.Url, handler.Authorization), Is.EqualTo(("https://api.exa.ai/search", $"Bearer {KEY}")));
        using (var request = JsonDocument.Parse(handler.RequestBody))
        {
            var root = request.RootElement;
            Assert.That(root.GetProperty("query").GetString(), Is.EqualTo(QUERY));
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("lite"));
            Assert.That(root.GetProperty("moderation").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("numResults").GetInt32(), Is.EqualTo(10));
            Assert.That(root.GetProperty("contents").GetProperty("highlights").GetProperty("maxCharacters").GetInt32(), Is.EqualTo(800));
        }

        Assert.That(found[0].Description, Does.StartWith("one aaa").And.Length.EqualTo(200));
        Assert.That(found[0].Excerpt, Has.Length.EqualTo(800));
        Assert.That((found[1].Title, found[1].Description), Is.EqualTo(("https://d.com/", (string?)null)));

        handler.Body = """{"results":[]}""";
        Assert.That(await exa.SearchAsync(QUERY), Is.Null);

        (ISearchService Engine, int Status, string Body)[] refusedQueries =
        [
            (deepSeek, 400, """{"error":{"message":"Content Exists Risk","type":"invalid_request_error","param":null,"code":"invalid_request_error"}}"""),
            (exa, 403, """{"requestId":"1","error":"Refused.","tag":"PROHIBITED_CONTENT"}""")
        ];
        foreach (var (engine, status, body) in refusedQueries)
        {
            (handler.Status, handler.Body) = ((HttpStatusCode)status, body);
            Assert.That(await engine.SearchAsync(QUERY), Is.Null, body);
        }

        (ISearchService Engine, int Status, string Body, string Reason)[] failures =
        [
            (deepSeek, 400, $$$"""{"error":{"message":"bad {{{QUERY}}}","code":"invalid_request_error"}}""", "400 invalid_request_error"),
            (deepSeek, 401, """{"error":{"message":"no","code":"invalid_request_error"}}""", "deepSeekApiKey"),
            (deepSeek, 402, """{"error":"text"}""", "402"),
            (exa, 401, """{"requestId":"1","error":"no","tag":"INVALID_API_KEY"}""", "exaApiKey"),
            (exa, 402, $$"""{"error":"{{QUERY}}","tag":"NO_MORE_CREDITS"}""", "402 NO_MORE_CREDITS"),
            (exa, 403, $$"""{"error":"no","tag":"{{QUERY}}"}""", "403"),
            (exa, 429, "[]", "429"),
            (exa, 502, "<html>bad gateway</html>", "502"),
            (exa, 200, "<html>ok</html>", "cannot read")
        ];
        foreach (var (engine, status, body, reason) in failures)
        {
            (handler.Status, handler.Body) = ((HttpStatusCode)status, body);
            var ex = Assert.ThrowsAsync<WebSearchException>(async () => await engine.SearchAsync(QUERY), body);
            Assert.That(ex!.Message, Does.Contain(reason).And.Not.Contain(QUERY).And.Not.Contain(KEY));
        }

        handler.TimesOut = true;
        Assert.ThrowsAsync<WebSearchException>(async () => await exa.SearchAsync(QUERY));
    }
}
