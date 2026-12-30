#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Commands;
using Discord.WebSocket;
using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Yml;
using NadekoBot.Db.Models;
using NadekoBot.Hosted;
using NadekoBot.Hosted.Endpoints;
using NadekoBot.Modules.Music;
using NadekoBot.Modules.Music.Services;
using NadekoBot.Modules.Owner.Services;
using NadekoBot.Modules.Utility.AiAgent;
using NadekoBot.Services;
using NadekoBot.Tests.Owner;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;
using Serilog;

namespace NadekoBot.Tests;

// Real Kestrel on a free port, so the tests see what a manager sees on the wire.
[TestFixture]
public sealed class ApiHttpTests
{
    private const string API_KEY = "placeholder-key-xxxxxxxxxxxxxxxx";
    private const string OWNER_A = "105635576866156544";
    private const string OWNER_B = "145521851676884992";
    private const string AVATAR_HASH = "0123456789abcdef0123456789abcdef";

    private string _dir = null!;
    private HostPaths _paths = null!;
    private WebApplication? _app;
    private HttpClient? _http;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nadeko-http-" + Guid.NewGuid().ToString("N"));
        _paths = new HostPaths(Path.Combine(_dir, "data"));
        Directory.CreateDirectory(_paths.DataDir);
    }

    [TearDown]
    public async Task TearDown()
    {
        _http?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();

        Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public async Task Health_ReportsEachStateTheIntentsAndTheLastUpdateResult()
    {
        var time = new FakeTimeProvider();
        var states = new BotBridge(time);

        Assert.That(states.Health(hasApiKey: false).Status, Is.EqualTo(HealthStatus.UNCONFIGURED));

        states.SetPhase(BotPhase.NoToken);
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.NO_TOKEN));
        states.SetPhase(BotPhase.InvalidToken);
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.INVALID_TOKEN));
        states.SetPhase(BotPhase.Starting);
        Assert.That(states.Health(true), Is.EqualTo(new BotHealth(HealthStatus.STARTING, null)));
        states.SetFailed(FailureReason.DISALLOWED_INTENTS);
        Assert.That(states.Health(true), Is.EqualTo(new BotHealth(HealthStatus.FAILED, FailureReason.DISALLOWED_INTENTS)));

        // A gateway close which lands before startup finishes keeps its status.
        Assert.That(states.SetReady(new ServiceCollection().BuildServiceProvider(), null), Is.False);
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.FAILED));

        states.SetPhase(BotPhase.Starting);
        Assert.That(states.SetReady(new ServiceCollection().BuildServiceProvider(), null), Is.True);
        Assert.That(states.Health(true), Is.EqualTo(new BotHealth(HealthStatus.OK, null)));

        states.MarkDisconnected();
        time.Advance(BotBridge.DisconnectGrace - TimeSpan.FromSeconds(1));
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.OK));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.DISCONNECTED));

        states.MarkConnected();
        Assert.That(states.Health(true).Status, Is.EqualTo(HealthStatus.OK));

        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        await StartAsync(API_KEY, bridge);

        var healthy = await _http!.GetStringAsync("/api/health");
        Assert.That(healthy, Does.Not.Contain("reason"));
        using (var none = JsonDocument.Parse(healthy))
            Assert.That(none.RootElement.GetProperty("update").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(healthy, Does.Not.Contain("intents"));

        bridge.SetIntents(new IntentState(false, true, true));
        using (var fitted = JsonDocument.Parse(await _http.GetStringAsync("/api/health")))
        {
            Assert.That(fitted.RootElement.GetProperty("intents").GetRawText(),
                Is.EqualTo("""{"presence":false,"members":true,"messageContent":true}"""));
        }

        bridge.SetIntents(IntentState.All);
        bridge.SetFailed(FailureReason.STARTUP_FAILED);
        var failedStart = JsonSerializer.Deserialize(await _http.GetStringAsync("/api/health"), ApiJsonContext.Default.HealthDto);
        Assert.That(failedStart,
            Is.EqualTo(new HealthDto(HealthStatus.FAILED,
                0,
                1,
                StatsService.BotVersion,
                FailureReason.STARTUP_FAILED,
                Intents: new HealthIntentsDto(true, true, true))));

        bridge.SetPhase(BotPhase.NoToken);
        File.WriteAllText(_paths.UpdateResult, "rollback_failed:7.6.1:no_previous_install\n");
        await RestartAsync(API_KEY, bridge);
        using (var failed = JsonDocument.Parse(await _http!.GetStringAsync("/api/health")))
        {
            Assert.That(failed.RootElement.GetProperty("update").GetRawText(),
                Is.EqualTo("""{"result":"rollback_failed","version":"7.6.1","reason":"no_previous_install"}"""));
            Assert.That(failed.RootElement.TryGetProperty("reason", out _), Is.False);
        }

        // The file is read at startup only: the apply step writes it before the bot starts.
        File.WriteAllText(_paths.UpdateResult, "applied:7.6.2\n");
        using (var cached = JsonDocument.Parse(await _http.GetStringAsync("/api/health")))
            Assert.That(cached.RootElement.GetProperty("update").GetProperty("version").GetString(), Is.EqualTo("7.6.1"));

        await RestartAsync(API_KEY, bridge);
        using (var applied = JsonDocument.Parse(await _http!.GetStringAsync("/api/health")))
        {
            Assert.That(applied.RootElement.GetProperty("update").GetRawText(),
                Is.EqualTo("""{"result":"applied","version":"7.6.2","reason":null}"""));
        }
    }

    [Test]
    public async Task Creds_FirstUseSetsTheKeyAndOwnersAndANewTokenDropsTheStoredIntents()
    {
        File.WriteAllText(_paths.Creds, Yaml.Serializer.Serialize(new Creds { Token = "tok" }));
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        await StartAsync(string.Empty, bridge);

        Assert.That(await HealthAsync(), Is.EqualTo(HealthStatus.UNCONFIGURED));

        using (var shortKey = await _http!.PutAsync("/api/creds", Json(new { apiKey = "short" })))
            await AssertErrorAsync(shortKey, HttpStatusCode.BadRequest, "invalid_value");

        using (var noOwners = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, ownerIds = Array.Empty<string>() })))
            await AssertErrorAsync(noOwners, HttpStatusCode.BadRequest, "invalid_value");

        Assert.That(await HealthAsync(), Is.EqualTo(HealthStatus.UNCONFIGURED));

        using (var ok = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, ownerIds = new[] { OWNER_A } })))
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        Assert.That(CredsFile.Read(_paths.Creds)!.OwnerIds, Is.EqualTo(new[] { ulong.Parse(OWNER_A) }));

        // The key applies at once, so a second caller which raced the first one cannot replace it.
        using (var raced = await _http.PutAsync("/api/creds", Json(new { apiKey = new string('z', 40) })))
            await AssertErrorAsync(raced, HttpStatusCode.Unauthorized, "unauthorized");

        Assert.That(ApiSettingsFile.LoadOrCreate(_paths.ApiSettings).ApiKey, Is.EqualTo(API_KEY));
        Assert.That(CredsFile.Read(_paths.Creds)!.Token, Is.EqualTo("tok"));

        await RestartAsync(API_KEY, bridge);

        using (var noBearer = await _http!.PutAsync("/api/creds", Json(new { apiKey = API_KEY, token = "" })))
            await AssertErrorAsync(noBearer, HttpStatusCode.Unauthorized, "unauthorized");

        Authorize();
        var stored = new IntentState(true, false, true);
        IntentsFile.Write(_paths.Intents, stored);
        IntentsFile.Write(_paths.IntentsRetry, stored);
        using (var owners = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, ownerIds = new[] { OWNER_A } })))
            Assert.That(owners.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        using (var same = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, token = "tok" })))
            Assert.That(same.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        Assert.That(IntentsFile.Read(_paths.Intents), Is.EqualTo(stored));
        Assert.That(IntentsFile.Read(_paths.IntentsRetry), Is.EqualTo(stored));

        using (var changed = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, token = "other" })))
            Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        Assert.That(File.Exists(_paths.Intents), Is.False);
        Assert.That(File.Exists(_paths.IntentsRetry), Is.False);
        Assert.That(CredsFile.Read(_paths.Creds)!.Token, Is.EqualTo("other"));

        using (var clear = await _http.PutAsync("/api/creds", Json(new { apiKey = API_KEY, token = "" })))
            Assert.That(clear.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        Assert.That(CredsFile.Read(_paths.Creds)!.Token, Is.Empty);
        Assert.That(CredsFile.Read(_paths.Creds)!.OwnerIds, Is.EqualTo(new[] { ulong.Parse(OWNER_A) }));
    }

    [Test]
    public async Task Owners_ReplaceTheListWithoutARestart()
    {
        File.WriteAllText(_paths.Creds, Yaml.Serializer.Serialize(new Creds { Token = "tok", OwnerIds = [ulong.Parse(OWNER_A)] }));
        var creds = new FileCredsProvider(_paths.Creds);
        using var db = new TestDbService();
        await using (var ctx = db.GetDbContext())
        {
            await ctx.GetTable<DiscordUser>().InsertAsync(() => new DiscordUser { UserId = ulong.Parse(OWNER_B), Username = "stored", AvatarId = AVATAR_HASH });
            await ctx.GetTable<DiscordUser>().InsertAsync(() => new DiscordUser { UserId = ulong.Parse(OWNER_A), Username = DiscordUser.DEFAULT_USERNAME, AvatarId = "" });
        }

        using var client = new DiscordSocketClient();
        var services = new ServiceCollection()
            .AddSingleton<IBotCredsProvider>(creds)
            .AddSingleton<DbService>(db)
            .AddSingleton(client)
            .BuildServiceProvider();
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        bridge.SetReady(services, null);
        await StartAsync(API_KEY, bridge);
        Authorize();

        Assert.That(await _http!.GetStringAsync("/api/owners"), Is.EqualTo($$"""{"owners":[{"id":"{{OWNER_A}}","avatarUrl":null}]}"""));

        object[] refused =
        [
            new { ids = Array.Empty<string>() },
            new { },
            new { ids = new[] { "123" } },
            new { ids = new[] { "0" + OWNER_A[1..] } },
            new { ids = new[] { OWNER_A + "x" } },
            new { ids = Enumerable.Range(0, OwnerIdList.MAX_OWNERS + 1).Select(i => (ulong.Parse(OWNER_A) + (ulong)i).ToString()).ToArray() }
        ];
        foreach (var body in refused)
        {
            using var res = await _http.PutAsync("/api/owners", Json(body));
            await AssertErrorAsync(res, HttpStatusCode.BadRequest, "invalid_value");
        }

        Assert.That(CredsFile.Read(_paths.Creds)!.OwnerIds, Is.EqualTo(new[] { ulong.Parse(OWNER_A) }));

        using var ok = await _http.PutAsync("/api/owners", Json(new { ids = new[] { OWNER_B, OWNER_A, OWNER_B } }));
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await ok.Content.ReadAsStringAsync(),
            Is.EqualTo($$"""{"owners":[{"id":"{{OWNER_B}}","name":"stored","avatarUrl":"https://cdn.discordapp.com/avatars/{{OWNER_B}}/{{AVATAR_HASH}}.png?size=64"},{"id":"{{OWNER_A}}","avatarUrl":null}]}"""));

        var expected = new[] { ulong.Parse(OWNER_B), ulong.Parse(OWNER_A) };
        Assert.That(creds.GetCreds().OwnerIds, Is.EqualTo(expected));
        Assert.That(CredsFile.Read(_paths.Creds)!.OwnerIds, Is.EqualTo(expected));
        Assert.That(CredsFile.Read(_paths.Creds)!.Token, Is.EqualTo("tok"));
    }

    [Test]
    public async Task Presence_SavesTheStatusRefusesBadValuesAndLimitsChanges()
    {
        using var db = new TestDbService();
        using var client = new DiscordSocketClient();
        var bss = await StartPresenceApiAsync(db, client);

        try
        {
            Assert.That(await _http!.GetStringAsync("/api/presence"),
                Is.EqualTo("""{"status":"online","activity":null,"rotating":true}"""));

            const string saved = """{"status":"idle","activity":{"type":"streaming","text":"live","url":"https://twitch.tv/nadeko"},"rotating":false}""";
            var valid = new { status = "idle", activity = new { type = "streaming", text = " live ", url = "https://twitch.tv/nadeko" } };
            using (var ok = await _http.PutAsync("/api/presence", Json(valid)))
            {
                Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await ok.Content.ReadAsStringAsync(), Is.EqualTo(saved));
            }

            object[] refused =
            [
                new { status = "offline", activity = (object?)null },
                new { status = "online", activity = new { type = "streaming", text = "live", url = "https://example.com/live" } },
                new { status = "online", activity = new { type = "playing", text = "x", url = "https://twitch.tv/nadeko" } }
            ];
            foreach (var body in refused)
            {
                using var res = await _http.PutAsync("/api/presence", Json(body));
                await AssertErrorAsync(res, HttpStatusCode.BadRequest, "invalid_value");
            }

            using (var noActivity = await _http.PutAsync("/api/presence", Json(new { status = "online" })))
                await AssertErrorAsync(noActivity, HttpStatusCode.BadRequest, "bad_request");

            Assert.That(await _http.GetStringAsync("/api/presence"), Is.EqualTo(saved));

            Assert.That(1 + refused.Length + 1, Is.EqualTo(ApiLimits.PRESENCE_CHANGES), "refused PUTs count toward the limit too");

            using (var limited = await _http.PutAsync("/api/presence", Json(valid)))
                await AssertErrorAsync(limited, (HttpStatusCode)429, "rate_limited");

            using (var read = await _http.GetAsync("/api/presence"))
                Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            BotPresenceTests.ResetConfig(bss);
        }
    }

    [Test]
    public async Task Rotation_ReplacesTheListRefusesBadBodiesAndSharesTheRulesOfTheCommand()
    {
        using var db = new TestDbService();
        using var client = new DiscordSocketClient();
        var bss = await StartPresenceApiAsync(db, client);

        try
        {
            const string saved = """{"enabled":true,"max":50,"statuses":[{"type":"watching","text":"b"},{"type":"custom","text":"a"}]}""";
            object[] rows = [new { type = "watching", text = " b " }, new { type = "custom", text = "a" }];

            // The same request two times must not turn the rotation off.
            for (var i = 0; i < 2; i++)
            {
                using var ok = await _http!.PutAsync("/api/presence/rotation", Json(new { enabled = true, statuses = rows }));
                Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await ok.Content.ReadAsStringAsync(), Is.EqualTo(saved));
            }

            var tooLong = new { type = "playing", text = new string('a', 129) };
            using (var res = await _http!.PutAsync("/api/presence/rotation", Json(new { enabled = false, statuses = new[] { rows[0], tooLong } })))
                await AssertErrorAsync(res, HttpStatusCode.BadRequest, "invalid_value");

            using (var res = await _http.PutAsync("/api/presence/rotation", Json(new { enabled = true, statuses = Enumerable.Repeat(rows[0], 51) })))
                await AssertErrorAsync(res, HttpStatusCode.Conflict, "limit_reached");

            using (var res = await _http.PutAsync("/api/presence/rotation", Json(new { statuses = rows })))
                await AssertErrorAsync(res, HttpStatusCode.BadRequest, "bad_request");

            Assert.That(await _http.GetStringAsync("/api/presence/rotation"), Is.EqualTo(saved));

            using (var limited = await _http.PutAsync("/api/presence", Json(new { status = "online", activity = (object?)null })))
                await AssertErrorAsync(limited, (HttpStatusCode)429, "rate_limited");

            var svc = BotPresenceTests.CreateService(db, bss, client);
            Assert.That(await svc.AddPlaying(ActivityType.Streaming, "live"), Is.EqualTo(PresenceError.Url));
            Assert.That(await svc.AddPlaying(ActivityType.Playing, tooLong.text), Is.EqualTo(PresenceError.Text));
            Assert.That(await svc.AddPlaying(ActivityType.Competing, "c"), Is.EqualTo(PresenceError.None));
            Assert.That(svc.GetRotatingStatuses().Select(static x => x.Status), Is.EqualTo(new[] { "b", "a", "c" }));

            var full = Enumerable.Repeat((ActivityType.Playing, (string?)"x"), BotPresence.MAX_ROTATING).ToArray();
            Assert.That(await svc.SetRotationAsync(true, full), Is.EqualTo(PresenceError.None));
            Assert.That(await svc.AddPlaying(ActivityType.Playing, "y"), Is.EqualTo(PresenceError.TooMany));

            // An empty list and a stopped rotation both show the saved activity again.
            await svc.OnReadyAsync();
            await svc.SetActivityAsync(ActivityType.Playing, "saved");
            foreach (var enabled in new[] { true, false })
            {
                await client.SetGameAsync("old entry");
                Assert.That(await svc.SetRotationAsync(enabled, enabled ? [] : full), Is.EqualTo(PresenceError.None));
                Assert.That(client.Activity?.Name, Is.EqualTo("saved"), $"enabled: {enabled}");
                Assert.That(svc.GetPresence().Rotating, Is.EqualTo(enabled));
            }
        }
        finally
        {
            BotPresenceTests.ResetConfig(bss);
        }
    }

    private async Task<BotConfigService> StartPresenceApiAsync(TestDbService db, DiscordSocketClient client)
    {
        var bss = BotPresenceTests.CreateConfig();
        bss.ModifyConfig(static c => c.RotateStatuses = true);
        var services = new ServiceCollection()
            .AddSingleton(BotPresenceTests.CreateService(db, bss, client))
            .BuildServiceProvider();
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        bridge.SetReady(services, null);
        await StartAsync(API_KEY, bridge);
        Authorize();
        return bss;
    }
    [Test]
    public async Task Logs_StreamTheTailThenNewLinesWhileTheBotIsDown()
    {
        using var logs = new LogStreamService(TimeProvider.System);
        logs.AddSecrets(null, API_KEY);
        using var logger = new LoggerConfiguration().WriteTo.Sink(logs.Sink).CreateLogger();
        foreach (var line in new[] { "one", "two", "three" })
            logger.Information("line {Name}", line);

        await ApiLogStreamTests.WaitForLinesAsync(logs, 3);

        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.NoToken);
        await StartAsync(API_KEY, bridge, logs);
        Authorize();

        using (var negative = await _http!.GetAsync("/api/logs?tail=-1"))
            await AssertErrorAsync(negative, HttpStatusCode.BadRequest, "invalid_value");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var res = await _http.GetAsync("/api/logs?tail=2", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(res.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/event-stream"));
        Assert.That(res.Headers.CacheControl?.NoStore, Is.True);

        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        Assert.That(await ReadLogTextAsync(reader, cts.Token), Is.EqualTo("line two"));
        Assert.That(await ReadLogTextAsync(reader, cts.Token), Is.EqualTo("line three"));

        logger.Warning("line {Key}", API_KEY);
        Assert.That(await ReadLogTextAsync(reader, cts.Token), Is.EqualTo("line " + LogStreamService.REDACTED));
    }

    private static async Task<string?> ReadLogTextAsync(StreamReader reader, CancellationToken ct)
    {
        var data = await reader.ReadLineAsync(ct);
        Assert.That(data, Does.StartWith("data: "));
        Assert.That(await reader.ReadLineAsync(ct), Is.Empty);
        var line = JsonSerializer.Deserialize(data!["data: ".Length..], ApiJsonContext.Default.LogLineDto)!;
        return line.Text;
    }

    [Test]
    public async Task AiKey_IsWriteOnlyAndAppliesWithoutARestart()
    {
        File.WriteAllText(_paths.Creds, Yaml.Serializer.Serialize(new Creds { Token = "tok", Gpt3ApiKey = "old" }));
        var creds = new FileCredsProvider(_paths.Creds);
        var seen = new List<(string Key, string ApiUrl)>();
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        var aiConfig = new AiAgentConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(true));
        aiConfig.ModifyConfig(static c =>
        {
            c.ApiUrl = "https://user:secret@example.com/api?key=secret";
            c.ModelName = "own-model";
            c.Models = ["other-model"];
        });
        bridge.SetReady(
            new ServiceCollection().AddSingleton<IBotCredsProvider>(creds).AddSingleton(aiConfig).BuildServiceProvider(),
            null);
        await StartAsync(API_KEY, bridge);
        Authorize();

        using (var bad = await _http!.PutAsync("/api/ai-key", Json(new { key = "has space" })))
            await AssertErrorAsync(bad, HttpStatusCode.BadRequest, "invalid_value");

        using (var set = await _http.PutAsync("/api/ai-key", Json(new { key = "sk-test" })))
            Assert.That(set.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        var status = await _http.GetStringAsync("/api/ai-key");
        Assert.That(status, Is.EqualTo("""{"set":true,"provider":null,"host":"example.com"}"""));
        Assert.That(creds.GetCreds().AiApiKey, Is.EqualTo("sk-test"));
        Assert.That(CredsFile.Read(_paths.Creds)!.Token, Is.EqualTo("tok"));
        if (!OperatingSystem.IsWindows())
            Assert.That(File.GetUnixFileMode(_paths.Creds), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));

        using (var unknown = await _http.PutAsync("/api/ai-key", Json(new { key = "sk-new", provider = "http://10.0.0.1" })))
            await AssertErrorAsync(unknown, HttpStatusCode.BadRequest, "invalid_value");

        Assert.That((creds.GetCreds().AiApiKey, aiConfig.Data.ModelName), Is.EqualTo(("sk-test", "own-model")));

        // The new provider must never see the old key.
        creds.Reloaded = () => seen.Add((creds.GetCreds().AiApiKey, aiConfig.Data.ApiUrl));
        using (var change = await _http.PutAsync("/api/ai-key", Json(new { key = "sk-new", provider = "deepseek" })))
            Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That(seen, Is.EqualTo(new[]
        {
            ("", "https://user:secret@example.com/api?key=secret"),
            ("sk-new", "https://api.deepseek.com")
        }));
        Assert.That((aiConfig.Data.ModelName, aiConfig.Data.Models.Count), Is.EqualTo(("deepseek-flash", 0)));

        // A new key for the same provider keeps the model of the owner.
        aiConfig.ModifyConfig(static c => c.ModelName = "deepseek-v4-pro");
        using (var same = await _http.PutAsync("/api/ai-key", Json(new { key = "sk-two", provider = "deepseek" })))
            Assert.That(same.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That((creds.GetCreds().AiApiKey, aiConfig.Data.ModelName), Is.EqualTo(("sk-two", "deepseek-v4-pro")));

        using (var clear = await _http.DeleteAsync("/api/ai-key"))
            Assert.That(clear.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        Assert.That(await _http.GetStringAsync("/api/ai-key"), Is.EqualTo("""{"set":false,"provider":"deepseek","host":"api.deepseek.com"}"""));
        Assert.That(CredsFile.Read(_paths.Creds)!.Gpt3ApiKey, Is.Empty);
    }

    [Test]
    public async Task FrameworkErrors_HaveErrorBodiesAndDiskReportsTheDataVolume()
    {
        await StartAsync(API_KEY, new BotBridge());

        // Without the key, a wrong method or an unknown path must not tell which routes exist.
        using (var probe = await _http!.PostAsync("/api/status", null))
            await AssertErrorAsync(probe, HttpStatusCode.Unauthorized, "unauthorized");
        using (var probe = await _http.GetAsync("/api/nope"))
            await AssertErrorAsync(probe, HttpStatusCode.Unauthorized, "unauthorized");
        using (var anonymous = await _http.GetAsync("/api/system/disk"))
            await AssertErrorAsync(anonymous, HttpStatusCode.Unauthorized, "unauthorized");

        Authorize();

        using (var notFound = await _http.GetAsync("/api/nope"))
            await AssertErrorAsync(notFound, HttpStatusCode.NotFound, "not_found");

        using (var badJson = await _http.PutAsync("/api/creds",
                   new StringContent("{", Encoding.UTF8, "application/json")))
            await AssertErrorAsync(badJson, HttpStatusCode.BadRequest, "bad_request");

        using (var wrongType = await _http.PutAsync("/api/creds", new StringContent("x", Encoding.UTF8, "text/plain")))
            await AssertErrorAsync(wrongType, HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");

        // Without Expect: 100-continue the server can close the connection while the client still sends the body.
        using (var tooBigRequest = new HttpRequestMessage(HttpMethod.Put, "/api/creds"))
        {
            tooBigRequest.Content = new StringContent(new string('x', ApiLimits.MAX_REQUEST_BODY_BYTES + 1), Encoding.UTF8, "application/json");
            tooBigRequest.Headers.ExpectContinue = true;
            using var tooBig = await _http.SendAsync(tooBigRequest);
            await AssertErrorAsync(tooBig, HttpStatusCode.RequestEntityTooLarge, "too_large");
        }

        using (var missingField = await _http.PutAsync("/api/creds", Json(new { token = "x" })))
            await AssertErrorAsync(missingField, HttpStatusCode.BadRequest, "bad_request");

        using (var notZip = await _http.PostAsync("/api/backups/import",
                   new StringContent("PK", Encoding.UTF8, "text/plain")))
            await AssertErrorAsync(notZip, HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");

        using (var paddedId = await _http.GetAsync("/api/guilds/%201/roles"))
            await AssertErrorAsync(paddedId, HttpStatusCode.NotFound, "not_found");

        using (var wrongMethod = await _http.PostAsync("/api/health", null))
            await AssertErrorAsync(wrongMethod, HttpStatusCode.MethodNotAllowed, "method_not_allowed");

        using (var notReady = await _http.GetAsync("/api/status"))
            await AssertErrorAsync(notReady, HttpStatusCode.ServiceUnavailable, "not_ready");

        using (var json = JsonDocument.Parse(await _http.GetStringAsync("/api/system/disk")))
        {
            var root = json.RootElement;
            Assert.That(root.EnumerateObject().Select(static p => p.Name), Is.EqualTo(new[] { "usedBytes", "totalBytes" }));
            var used = root.GetProperty("usedBytes").GetInt64();
            var total = root.GetProperty("totalBytes").GetInt64();
            Assert.That(total, Is.GreaterThan(0));
            Assert.That(used, Is.InRange(0, total));
        }

        // A symlinked data folder is measured where it points, as the container's data volume is.
        var linked = Path.Combine(_dir, "linked");
        Directory.CreateSymbolicLink(linked, _paths.DataDir);
        Assert.That(ManagedEndpoints.ReadDiskUsage(linked)?.TotalBytes,
            Is.EqualTo(ManagedEndpoints.ReadDiskUsage(_paths.DataDir)?.TotalBytes));

        Assert.That(ManagedEndpoints.ReadDiskUsage(Path.Combine(_dir, "missing")), Is.Null);
    }

    [Test]
    public async Task Feed_StreamsUnnamedFramesAndKeepAlives()
    {
        var time = new FakeTimeProvider();
        using var idleFeed = new CommandFeedService(await FakeCommandHandler.CreateAsync(), time);
        using var idleSub = idleFeed.Subscribe()!;
        using var idleCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // The keepalive loop starts its timer on another thread, so advance until a tick lands.
        var keepAlive = idleSub.Reader.ReadAsync(idleCts.Token).AsTask();
        while (!keepAlive.IsCompleted)
        {
            time.Advance(CommandFeedService.KeepAliveInterval);
            await Task.Delay(10, idleCts.Token);
        }

        Assert.That((await keepAlive).IsKeepAlive, Is.True);

        var handler = await FakeCommandHandler.CreateAsync();
        using var feed = new CommandFeedService(handler, TimeProvider.System);
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        bridge.SetReady(new ServiceCollection().BuildServiceProvider(), feed);
        await StartAsync(API_KEY, bridge);
        Authorize();

        await handler.RaiseErrorAsync("boom");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var res = await _http!.GetAsync("/api/feed", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(res.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/event-stream"));

        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        var id = await reader.ReadLineAsync(cts.Token);
        var data = await reader.ReadLineAsync(cts.Token);

        Assert.That(id, Does.StartWith("id: "));
        Assert.That(data, Does.StartWith("data: "));
        Assert.That(await reader.ReadLineAsync(cts.Token), Is.Empty);
        using var json = JsonDocument.Parse(data!["data: ".Length..]);
        Assert.That(json.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
        Assert.That(json.RootElement.GetProperty("error").GetString(), Is.EqualTo("boom"));
        Assert.That(json.RootElement.GetProperty("id").GetInt64(), Is.EqualTo(long.Parse(id!["id: ".Length..])));

        var held = new List<FeedSubscription>();
        while (feed.Subscribe() is { } extra)
            held.Add(extra);

        Assert.That(held, Has.Count.EqualTo(CommandFeedService.MAX_SUBSCRIBERS - 1));
        using (var refused = await _http.GetAsync("/api/feed", cts.Token))
            await AssertErrorAsync(refused, HttpStatusCode.TooManyRequests, "too_many_streams");

        foreach (var sub in held)
            sub.Dispose();
    }

    [Test]
    public async Task Backups_CreateAndImportNeverOverwriteAnArchive()
    {
        using var db = new TestDbService();
        var services = new ServiceCollection().AddSingleton<DbService>(db).BuildServiceProvider();
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        bridge.SetReady(services, null);
        File.WriteAllText(Path.Combine(_paths.DataDir, "bot.yml"), "prefix: '.'");
        await StartAsync(API_KEY, bridge);
        Authorize();

        var taken = FillBackupNames();

        using (var created = await _http!.PostAsync("/api/backup", null))
            await AssertErrorAsync(created, HttpStatusCode.Conflict, "name_taken");

        using (var imported = await _http.PostAsync("/api/backups/import", Zip(("NadekoBot.db", BackupArchive.SqliteHeader.ToArray()))))
            await AssertErrorAsync(imported, HttpStatusCode.Conflict, "name_taken");

        Assert.That(taken.Select(File.ReadAllText), Is.All.EqualTo("keep"));
        Assert.That(Directory.GetFiles(_paths.BackupDir).Length, Is.EqualTo(taken.Length));

        foreach (var path in taken)
            File.Delete(path);

        using var ok = await _http.PostAsync("/api/backup", null);
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var dto = JsonSerializer.Deserialize(await ok.Content.ReadAsStringAsync(), ApiJsonContext.Default.BackupDto)!;
        var archive = Path.Combine(_paths.BackupDir, dto.FileName);

        Assert.That(BackupArchive.ValidateFile(archive, BackupLimits.Restore, out _), Is.Null);
        using (var zip = ZipFile.OpenRead(archive))
            Assert.That(zip.Entries.Select(static e => e.FullName), Is.EquivalentTo(new[] { "NadekoBot.db", "data/bot.yml" }));

        using var list = await _http.GetAsync("/api/backups");
        var listed = JsonSerializer.Deserialize(await list.Content.ReadAsStringAsync(),
            ApiJsonContext.Default.BackupDtoArray)!;
        Assert.That(listed.Select(static b => b.FileName), Is.EqualTo(new[] { dto.FileName }));
    }

    private string[] FillBackupNames()
    {
        Directory.CreateDirectory(_paths.BackupDir);
        var now = DateTime.UtcNow;
        var names = new string[10];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = Path.Combine(_paths.BackupDir, $"nadeko-backup-{now.AddSeconds(i - 2):yyyyMMdd-HHmmss}.zip");
            File.WriteAllText(names[i], "keep");
        }

        return names;
    }

    [Test]
    public async Task MusicSearchAndNotifications_ValidateTheQueryAndRefuseAGuildTheBotIsNotIn()
    {
        var music = Substitute.For<IMusicService>();
        music.SearchTracksAsync("lofi", 2).Returns(new MusicSearchResult(
        [
            new RemoteTrackInfo("dQw4w9WgXcQ",
                "Song",
                "https://youtube.com/watch?v=dQw4w9WgXcQ",
                string.Empty,
                TimeSpan.FromSeconds(212),
                MusicPlatform.Youtube)
        ], false));
        music.SearchTracksAsync("nothing", MusicEndpoints.DEFAULT_SEARCH_LIMIT).Returns(new MusicSearchResult([], false));
        music.SearchTracksAsync("down", MusicEndpoints.DEFAULT_SEARCH_LIMIT).Returns(new MusicSearchResult([], true));
        using var db = new TestDbService();
        using var client = new DiscordSocketClient();
        await StartMusicApiAsync(music, db, client);

        Assert.That(await _http!.GetStringAsync("/api/music/search?q=lofi&limit=2"),
            Is.EqualTo("""{"tracks":[{"id":"dQw4w9WgXcQ","title":"Song","url":"https://youtube.com/watch?v=dQw4w9WgXcQ","thumbnail":null,"durationSec":212}]}"""));
        Assert.That(await _http.GetStringAsync("/api/music/search?q=nothing"), Is.EqualTo("""{"tracks":[]}"""));

        using (var down = await _http.GetAsync("/api/music/search?q=down"))
            await AssertErrorAsync(down, HttpStatusCode.ServiceUnavailable, "music_unavailable");

        string[] refused =
        [
            "/api/music/search", "/api/music/search?q=%20", "/api/music/search?q=" + new string('a', 201),
            "/api/music/search?q=x&limit=0", "/api/music/search?q=x&limit=6"
        ];
        foreach (var path in refused)
        {
            using var res = await _http.GetAsync(path);
            await AssertErrorAsync(res, HttpStatusCode.BadRequest, "invalid_value");
        }

        using (var noGuild = await _http.GetAsync("/api/guilds/123/music"))
            await AssertErrorAsync(noGuild, HttpStatusCode.NotFound, "not_found");
        using (var noGuildAdd = await _http.PostAsync("/api/guilds/123/music/tracks", Json(new { query = "x" })))
            await AssertErrorAsync(noGuildAdd, HttpStatusCode.NotFound, "not_found");

        (HttpMethod Method, string Path)[] routes =
        [
            (HttpMethod.Get, "feeds"), (HttpMethod.Post, "feeds"), (HttpMethod.Put, "feeds/1"), (HttpMethod.Delete, "feeds/1"),
            (HttpMethod.Get, "streams"), (HttpMethod.Post, "streams"), (HttpMethod.Put, "streams/1"),
            (HttpMethod.Delete, "streams/1"), (HttpMethod.Put, "streams/settings")
        ];
        foreach (var (method, path) in routes)
        {
            using var req = new HttpRequestMessage(method, "/api/guilds/123/" + path);
            if (method != HttpMethod.Get && method != HttpMethod.Delete)
                req.Content = Json(new { url = "https://example.com/feed.xml", channelId = "1" });

            using var res = await _http!.SendAsync(req);
            await AssertErrorAsync(res, HttpStatusCode.NotFound, "not_found");
        }
    }

    [Test]
    public async Task MusicPlaylists_SaveListReplaceAndDeleteAndRefuseOtherLinks()    {
        using var db = new TestDbService();
        using var client = new DiscordSocketClient();
        var music = new MusicService(null!, null!, db, null!, null!, client, null!, null!, null!, null!, null!, null!,
            null!);
        await StartMusicApiAsync(music, db, client);

        var songs = new[]
        {
            new { title = "One", url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PLabcdefghijklmnop" },
            new { title = "Two", url = "https://youtu.be/9bZkp7q19f0?t=10" },
            new { title = " Three ", url = "https://music.youtube.com/watch?feature=share&v=kJQP7kiw5Fk" }
        };
        int id;
        using (var created = await _http!.PostAsync("/api/music/playlists", Json(new { name = " Chill ", songs })))
        {
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var dto = JsonSerializer.Deserialize(await created.Content.ReadAsStringAsync(), ApiJsonContext.Default.PlaylistDto)!;
            Assert.That(dto.Name, Is.EqualTo("Chill"));
            Assert.That(dto.SongCount, Is.EqualTo(3));
            Assert.That(dto.Songs.Select(static s => s.Title), Is.EqualTo(new[] { "One", "Two", "Three" }));
            Assert.That(dto.Songs.Select(static s => s.Url),
                Is.EqualTo(new[]
                {
                    "https://youtube.com/watch?v=dQw4w9WgXcQ", "https://youtube.com/watch?v=9bZkp7q19f0",
                    "https://youtube.com/watch?v=kJQP7kiw5Fk"
                }));
            id = dto.Id;
        }

        using (var empty = await _http.PostAsync("/api/music/playlists", Json(new { name = "Empty", songs = Array.Empty<object>() })))
            Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var page = JsonSerializer.Deserialize(await _http.GetStringAsync("/api/music/playlists"), ApiJsonContext.Default.PlaylistPageDto)!;
        Assert.That(page.Total, Is.EqualTo(2));
        Assert.That(page.Playlists.Select(static p => (p.Name, p.SongCount)), Is.EqualTo(new[] { ("Empty", 0), ("Chill", 3) }));

        var tooMany = Enumerable.Repeat(songs[0], PlaylistEndpoints.MAX_SONGS + 1).ToArray();
        object[] refused =
        [
            new { name = "Chill", songs = new[] { new { title = "Sc", url = "https://soundcloud.com/a/b" } } },
            new { name = "Chill", songs = new[] { new { title = "List", url = "https://youtube.com/playlist?list=PLabcdefghijklmnop" } } },
            new { name = "Chill", songs = new[] { new { title = "Fake", url = "https://youtube.com.evil.com/watch?v=dQw4w9WgXcQ" } } },
            new { name = "Chill", songs = new[] { new { title = " ", url = "https://youtu.be/dQw4w9WgXcQ" } } },
            new { name = " ", songs },
            new { name = new string('a', PlaylistEndpoints.MAX_NAME_LENGTH + 1), songs },
            new { name = "Chill", songs = tooMany },
            new { name = "Chill" }
        ];
        foreach (var body in refused)
        {
            using var res = await _http.PutAsync($"/api/music/playlists/{id}", Json(body));
            await AssertErrorAsync(res, HttpStatusCode.BadRequest, "invalid_value");
        }

        var replacement = new { name = "Chill 2", by = "123", songs = new[] { new { title = "Four", url = "http://m.youtube.com/watch?v=OPf0YbXqDm0" } } };
        using (var replaced = await _http.PutAsync($"/api/music/playlists/{id}", Json(replacement)))
            Assert.That(replaced.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var read = JsonSerializer.Deserialize(await _http.GetStringAsync($"/api/music/playlists/{id}"), ApiJsonContext.Default.PlaylistDto)!;
        Assert.That((read.Id, read.Name, read.AuthorId, read.SongCount), Is.EqualTo((id, "Chill 2", "0", 1)));
        Assert.That(read.Songs, Is.EqualTo(new[] { new PlaylistSongDto("Four", "https://youtube.com/watch?v=OPf0YbXqDm0") }));
        Assert.That(await CountSongsAsync(db), Is.EqualTo(1));

        using (var missing = await _http.PutAsync("/api/music/playlists/9999", Json(replacement)))
            await AssertErrorAsync(missing, HttpStatusCode.NotFound, "not_found");

        using (var deleted = await _http.DeleteAsync($"/api/music/playlists/{id}"))
            Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        using (var gone = await _http.GetAsync($"/api/music/playlists/{id}"))
            await AssertErrorAsync(gone, HttpStatusCode.NotFound, "not_found");
        using (var again = await _http.DeleteAsync($"/api/music/playlists/{id}"))
            await AssertErrorAsync(again, HttpStatusCode.NotFound, "not_found");
        Assert.That(await CountSongsAsync(db), Is.Zero);
    }

    private static async Task<int> CountSongsAsync(TestDbService db)
    {
        await using var ctx = db.GetDbContext();
        return await ctx.GetTable<PlaylistSong>().CountAsyncLinqToDB();
    }

    private async Task StartMusicApiAsync(IMusicService music, TestDbService db, DiscordSocketClient client)
    {
        var services = new ServiceCollection()
            .AddSingleton(music)
            .AddSingleton<DbService>(db)
            .AddSingleton(client)
            .BuildServiceProvider();
        var bridge = new BotBridge();
        bridge.SetPhase(BotPhase.Starting);
        bridge.SetReady(services, null);
        await StartAsync(API_KEY, bridge);
        Authorize();
    }
    private async Task StartAsync(string apiKey, BotBridge bridge, LogStreamService? logs = null)
    {
        var settings = new ApiSettings { Port = 0 }.WithKey(apiKey);
        _app = ApiHost.Build(
            new HostContext(HostMode.Standalone, 0, 1),
            _paths,
            settings,
            bridge,
            new RestoreTarget(Path.Combine(_paths.DataDir, "NadekoBot.db")),
            logs);

        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    private async Task RestartAsync(string apiKey, BotBridge bridge)
    {
        _http?.Dispose();
        await _app!.DisposeAsync();
        await StartAsync(apiKey, bridge);
    }

    private void Authorize()
        => _http!.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", API_KEY);

    private async Task<string?> HealthAsync()
    {
        var dto = JsonSerializer.Deserialize(await _http!.GetStringAsync("/api/health"), ApiJsonContext.Default.HealthDto);
        return dto?.Status;
    }

    private static async Task AssertErrorAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        Assert.That(res.StatusCode, Is.EqualTo(status));
        var body = JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(), ApiJsonContext.Default.ErrorDto);
        Assert.That(body?.Error, Is.EqualTo(code));
    }

    private static StringContent Json<T>(T value)
        => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static ByteArrayContent Zip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var w = archive.CreateEntry(name).Open();
                w.Write(content);
            }
        }

        var body = new ByteArrayContent(ms.ToArray());
        body.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return body;
    }

    private sealed class FileCredsProvider(string path) : IBotCredsProvider
    {
        private Creds _creds = CredsFile.Read(path)!;

        public Action? Reloaded { get; set; }

        public void Reload()
        {
            _creds = CredsFile.Read(path)!;
            Reloaded?.Invoke();
        }

        public IBotCreds GetCreds()
            => _creds;

        public void ModifyCredsFile(Action<IBotCreds> func)
            => throw new NotSupportedException();
    }

    private sealed class FakeCommandHandler : ICommandHandler
    {
        private readonly CommandInfo _cmd;

        private FakeCommandHandler(CommandInfo cmd)
            => _cmd = cmd;

        public static async Task<FakeCommandHandler> CreateAsync()
        {
            var module = await new CommandService()
                .CreateModuleAsync(string.Empty, static b => b
                    .WithName("Utility")
                    .AddCommand("ping", static (_, _, _, _) => Task.CompletedTask, static _ => { }));
            return new(module.Commands[0]);
        }

        public event Func<IUserMessage, CommandInfo, Task> CommandExecuted = static (_, _) => Task.CompletedTask;
        public event Func<CommandInfo, ITextChannel?, string, Task> CommandErrored = static (_, _, _) => Task.CompletedTask;

        public Task RaiseErrorAsync(string error)
            => CommandErrored(_cmd, null, error);

        public string GetPrefix(IGuild? ctxGuild)
            => ".";

        public string GetPrefix(ulong? id = null)
            => ".";

        public string SetDefaultPrefix(string toSet)
            => toSet;

        public string SetPrefix(IGuild ctxGuild, string toSet)
            => toSet;

        public Task RemovePrefixAsync(ulong guildId)
            => Task.CompletedTask;

        public Task<CommandRunResult> TryRunCommand(SocketGuild? guild, ISocketMessageChannel channel, IUserMessage usrMsg)
            => Task.FromResult(new CommandRunResult(CommandRunStatus.NotFound));
    }
}
