#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Nadeko.Common;
using NadekoBot.Common;
using NadekoBot.Common.Configs;
using NadekoBot.Hosted;
using NadekoBot.Hosted.Endpoints;
using NadekoBot.Modules.Gambling.Services;
using NadekoBot.Modules.Games;
using NadekoBot.Modules.Patronage;
using NadekoBot.Modules.Searches;
using NadekoBot.Services;
using NadekoBot.Tests.Waifu;
using NSubstitute;
using NUnit.Framework;

namespace NadekoBot.Tests;

[TestFixture]
public sealed class ConfigPolicyTests
{
    private static BotConfigService Bot()
        => new(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));

    private static PatronageConfig Patron(bool managed)
        => new(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(managed));

    [Test]
    public void Props_ReportTheirTypeAndLimitsAndRefuseValuesOutsideThem()
    {
        var bot = Bot();
        var gambling = new GamblingConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));

        Assert.That(bot.GetPropInfo("PREFIX"),
            Is.EqualTo(new ConfigPropInfo(ConfigPropType.Text, MaxLength: BotConfigService.MAX_PREFIX_LENGTH)));
        Assert.That(bot.GetPropInfo("color.ok")!.Type, Is.EqualTo(ConfigPropType.Color));
        Assert.That(bot.GetPropInfo("checkforupdates")!.Type, Is.EqualTo(ConfigPropType.Switch));
        Assert.That(bot.GetPropInfo("locale")!.Type, Is.EqualTo(ConfigPropType.Language));
        Assert.That(bot.GetPropInfo("timezone")!.Type, Is.EqualTo(ConfigPropType.Timezone));

        var console = bot.GetPropInfo("console.type")!;
        Assert.That((console.Type, console.Options), Is.EqualTo((ConfigPropType.Choice, new[] { "Normal", "Simple", "None" })));

        var chance = gambling.GetPropInfo("gen.chance")!;
        Assert.That((chance.Type, chance.Min, chance.Max), Is.EqualTo((ConfigPropType.Decimal, (double?)0, (double?)1)));

        var minBet = gambling.GetPropInfo("minbet")!;
        Assert.That((minBet.Type, minBet.Min, minBet.Max), Is.EqualTo((ConfigPropType.Number, (double?)0, (double?)null)));

        Assert.That(bot.GetPropInfo("missing"), Is.Null);

        var registry = new ConfigRegistry([bot], new BotPolicy(false));
        var config = ((JsonHttpResult<ConfigDto>)ApiEndpoints.GetConfig("bot", registry)).Value!;
        var prefixDto = config.Props.Single(static x => x.Prop == "prefix");
        var consoleDto = config.Props.Single(static x => x.Prop == "console.type");

        using var prefixJson = JsonDocument.Parse(JsonSerializer.Serialize(prefixDto, ApiJsonContext.Default.ConfigPropDto));
        Assert.That(prefixJson.RootElement.GetProperty("type").GetString(), Is.EqualTo("text"));
        Assert.That(prefixJson.RootElement.GetProperty("maxLength").GetInt32(), Is.EqualTo(BotConfigService.MAX_PREFIX_LENGTH));

        using var consoleJson = JsonDocument.Parse(JsonSerializer.Serialize(consoleDto, ApiJsonContext.Default.ConfigPropDto));
        Assert.That(consoleJson.RootElement.GetProperty("type").GetString(), Is.EqualTo("choice"));
        Assert.That(consoleJson.RootElement.GetProperty("options").GetArrayLength(), Is.GreaterThan(1));

        var fish = new FishConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));
        var searches = new SearchesConfigService(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));
        var waifu = WaifuTestHelper.CreateConfigService();

        Assert.That(fish.SetSetting("chance.fish", "-1"), Is.False);
        Assert.That(fish.SetSetting("chance.trash", (FishConfigService.MAX_CHANCE_WEIGHT + 1).ToString()), Is.False);
        Assert.That(fish.SetSetting("currency.min", "0"), Is.False);
        Assert.That(searches.SetSetting("followedStreams.maxCount", "-2"), Is.False);
        Assert.That(searches.SetSetting("feeds.maxCount", (SearchesConfigService.MAX_PER_SERVER + 1).ToString()), Is.False);
        Assert.That(waifu.SetSetting("decay", "101"), Is.False);
        Assert.That(bot.SetSetting("prefix", new string('!', BotConfigService.MAX_PREFIX_LENGTH + 1)), Is.False);
        Assert.That(bot.SetSetting("prefix", " "), Is.False);
        Assert.That(bot.SetSetting("help.text", new string('a', BotConfigService.MAX_HELP_TEXT_LENGTH + 1)), Is.False);

        Assert.That(waifu.SetSetting("decay", "100"), Is.True);
        Assert.That(waifu.GetSetting("decay"), Is.EqualTo("100"));

        const string imagesPath = "data/images.yml";
        var imagesBackup = System.IO.File.ReadAllText(imagesPath);
        try
        {
            var images = new ImagesConfig(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(true));
            var selfHostedImages = new ImagesConfig(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));
            var seria = new YamlSeria();
            Assert.That(seria.Serialize(new ImageUrls()), Is.EqualTo(seria.Serialize(images.Data)), "stock links in code");

            var longest = "https://example.com/" + new string('a', 488) + ".png";
            Assert.That(images.SetSetting("xp.bg", longest), Is.True);
            Assert.That(images.GetSetting("xp.bg"), Is.EqualTo(longest));
            foreach (var bad in new[]
                     {
                         "http://example.com/a.png", "file:///etc/passwd", "https://user:pass@example.com/a.png",
                         longest + "a", "https://example.com/a.png https://example.com/b.png"
                     })
                Assert.That(images.SetSetting("xp.bg", bad), Is.False, bad);

            // The link schemes are the only rule which differs between the bot types.
            Assert.That((selfHostedImages.SetSetting("xp.bg", "http://example.com/a.png"), selfHostedImages.SetSetting("xp.bg", "file:///srv/bg.png")),
                Is.EqualTo((true, true)));

            var nine = string.Join('\n', Enumerable.Range(0, 9).Select(static i => $"https://example.com/{i}.png"));
            Assert.That(images.SetSetting("dice", nine), Is.False);
            Assert.That(images.SetSetting("dice", nine + "\r\n\n  https://example.com/9.png  "), Is.True);
            Assert.That(images.GetSetting("dice"), Is.EqualTo(nine + "\nhttps://example.com/9.png"));
            Assert.That(images.SetSetting("coins.heads", ""), Is.False);
            Assert.That((images.SetSetting("waifu.hug", ""), images.GetSetting("waifu.hug")), Is.EqualTo((true, "")));

            var imagesRegistry = new ConfigRegistry([images], new BotPolicy(true));
            var imagesDto = ((JsonHttpResult<ConfigDto>)ApiEndpoints.GetConfig("images", imagesRegistry)).Value!;
            Assert.That(imagesDto.Props.Select(static x => (x.Prop, x.Type, x.Min, x.Max, x.MaxLength, x.Options)),
                Is.EquivalentTo(new (string, string, double?, double?, int?, IReadOnlyList<string>?)[]
                {
                    ("xp.bg", "image", null, null, 512, null), ("slots.bg", "image", null, null, 512, null),
                    ("slots.emojis", "imagelist", 7, 7, 512, null), ("dice", "imagelist", 10, 10, 512, null),
                    ("coins.heads", "imagelist", 1, 50, 512, null), ("coins.tails", "imagelist", 1, 50, 512, null),
                    ("currency", "imagelist", 0, 50, 512, null), ("waifu.hug", "imagelist", 0, 50, 512, null),
                    ("waifu.kiss", "imagelist", 0, 50, 512, null), ("waifu.pat", "imagelist", 0, 50, 512, null),
                    ("waifu.nom", "imagelist", 0, 50, 512, null)
                }));

            // Fifty long links are longer than the text limit of the API.
            var fifty = string.Join("\r\n", Enumerable.Range(0, 50).Select(static i => $"https://example.com/{i}/" + new string('a', 480)));
            var put = (JsonHttpResult<ConfigPropDto>)ApiEndpoints.SetConfig("images", "currency", new SetConfigRequest(fifty), imagesRegistry);
            Assert.That(put.Value!.Value!.Split('\n'), Has.Length.EqualTo(50));
            AssertError(ApiEndpoints.SetConfig("images", "currency", new SetConfigRequest(fifty + "\nhttps://example.com/x.png"), imagesRegistry),
                400,
                "invalid_value");
        }
        finally
        {
            System.IO.File.WriteAllText(imagesPath, imagesBackup);
        }
    }

    [Test]
    public void Policy_LocksHostSettingsOnlyOnManagedBotsWhereTheRegistryHidesAndRefusesThem()
    {
        var managed = new BotPolicy(true);
        var selfHosted = new BotPolicy(false);

        string[][] locked =
        [
            ["bot", "checkforupdates"], ["BOT", "Console.Type"], ["patron", "enabled"], ["music", "maxcachesizegb"],
            ["searches", "WEBENGINE"], ["searches", "imgEngine"],
            ["searches", "ytProvider"], ["searches", "ytdlpStreamChecks"]
        ];

        foreach (var pair in locked)
        {
            Assert.That(managed.IsLocked(pair[0], pair[1]), Is.True, string.Join('.', pair));
            Assert.That(selfHosted.IsLocked(pair[0], pair[1]), Is.False, string.Join('.', pair));
        }

        Assert.That(managed.IsLocked("bot", "prefix"), Is.False);
        Assert.That(managed.IsLocked("aiagent", "enabled"), Is.False);
        Assert.That(managed.IsLocked("searches", "feeds.maxCount"), Is.False);

        Assert.That(SearchEngineChoice.Img(new SearchesConfig { ImgSearchEngine = ImgSearchEngine.Google }, managed),
            Is.EqualTo(ImgSearchEngine.Bing));
        Assert.That(SearchEngineChoice.Img(new SearchesConfig { ImgSearchEngine = ImgSearchEngine.Google }, selfHosted),
            Is.EqualTo(ImgSearchEngine.Google));

        // An owner types the names as the comment in searches.yml shows them.
        foreach (var (name, engine) in new[] { ("deepseek", WebSearchEngine.DeepSeek), ("exa", WebSearchEngine.Exa) })
        {
            var paid = new YamlSeria().Deserialize<SearchesConfig>($"webSearchEngine: {name}");
            Assert.That((SearchEngineChoice.Web(paid, selfHosted), SearchEngineChoice.Web(paid, managed)), Is.EqualTo((engine, WebSearchEngine.Bing)));
        }

        var searches = new SearchesConfigService(new YamlSeria(), Substitute.For<IPubSub>(), selfHosted);
        Assert.That(searches.SetSetting("webEngine", "google"), Is.False);
        Assert.That(searches.SetSetting("imgEngine", "google"), Is.False);
        Assert.That(searches.GetPropInfo("webEngine")!.Options, Does.Contain("Bing").And.Contain("DeepSeek").And.Contain("Exa"));
        Assert.That(searches.GetPropInfo("webEngine")!.Options, Does.Not.Contain("Google"));
        Assert.That(searches.GetPropInfo("imgEngine")!.Options, Does.Contain("Bing"));
        Assert.That(searches.GetPropInfo("imgEngine")!.Options, Does.Not.Contain("Google"));
        Assert.That(Patron(true).IsEnabled, Is.False);

        var bot = Bot();
        var registry = new ConfigRegistry([bot, Patron(true)], managed);

        Assert.That(registry.Names, Is.EqualTo(new[] { "bot" }));

        var config = ((JsonHttpResult<ConfigDto>)ApiEndpoints.GetConfig("bot", registry)).Value!;
        var names = config.Props.Select(static x => x.Prop).ToArray();
        Assert.That(names, Does.Contain("prefix"));
        Assert.That(names, Has.None.EqualTo("checkforupdates").And.None.EqualTo("console.type"));

        AssertError(ApiEndpoints.SetConfig("bot", "CheckForUpdates", new SetConfigRequest("true"), registry), 403, "setting_locked");
        AssertError(ApiEndpoints.SetConfig("patron", "enabled", new SetConfigRequest("true"), registry), 403, "setting_locked");
        AssertError(ApiEndpoints.GetConfig("patron", registry), 404, "not_found");
        AssertError(ApiEndpoints.SetConfig("patron", "nope", new SetConfigRequest("true"), registry), 404, "not_found");

        var selfHostedRegistry = new ConfigRegistry([bot, Patron(false)], selfHosted);
        Assert.That(selfHostedRegistry.Names, Is.EqualTo(new[] { "bot", "patron" }));
        Assert.That(selfHostedRegistry.IsLocked("bot", "checkforupdates"), Is.False);
    }

    private static void AssertError(Microsoft.AspNetCore.Http.IResult result, int status, string code)
    {
        var json = (JsonHttpResult<ErrorDto>)result;
        Assert.That((json.StatusCode, json.Value!.Error), Is.EqualTo(((int?)status, code)));
    }

    [Test]
    public void FileValues_OutsideTheLimitsResetOnManagedBotsAndNullLikeTextSurvivesASave()
    {
        const string botPath = "data/bot.yml";
        const string imagesPath = "data/images.yml";
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nadeko-cfg-{System.Guid.NewGuid():N}.yml");
        var botBackup = System.IO.File.Exists(botPath) ? System.IO.File.ReadAllText(botPath) : null;
        var imagesBackup = System.IO.File.ReadAllText(imagesPath);
        try
        {
            // Self-hosted bots reset only the breaking values; both clamp.
            System.IO.File.WriteAllText(path, "version: 1\nlimit: 500\npercent: 150\nsize: 0\nname: way too long\ntitle: ' '\n");

            var managed = new LimitedConfigService(path, new BotPolicy(true));
            Assert.That((managed.Data.Limit, managed.Data.Percent, managed.Data.Size, managed.Data.Name, managed.Data.Title),
                Is.EqualTo((10, 50, 1, "default", "title")));

            var selfHosted = new LimitedConfigService(path, new BotPolicy(false));
            Assert.That((selfHosted.Data.Limit, selfHosted.Data.Percent, selfHosted.Data.Size, selfHosted.Data.Name, selfHosted.Data.Title),
                Is.EqualTo((500, 50, 1, "way too long", "title")));

            System.IO.File.WriteAllText(path, "version: 1\nlimit: 7\npercent: 20\nname: ok\ntitle: t\n");
            managed.Reload();
            Assert.That((managed.Data.Limit, managed.Data.Percent, managed.Data.Name, managed.Data.Title),
                Is.EqualTo((7, 20, "ok", "t")));

            System.IO.File.WriteAllText(path, "version: 1\ntitle: ~\n");
            managed.Reload();
            Assert.That(managed.Data.Title, Is.EqualTo("title"));
            Assert.That(new LimitedConfigService(path, new BotPolicy(false)).Data.Title, Is.EqualTo("title"));

            System.IO.File.WriteAllText(path, "version: 1\nname: '~'\ntitle: 'null'\n");
            var service = new LimitedConfigService(path, new BotPolicy(false));
            service.ModifyConfig(static c => c.Version = 2);
            Assert.That((service.Data.Name, service.Data.Title), Is.EqualTo(("~", "null")));

            var reloaded = new LimitedConfigService(path, new BotPolicy(false));
            Assert.That((reloaded.Data.Version, reloaded.Data.Name, reloaded.Data.Title), Is.EqualTo((2, "~", "null")));

            System.IO.File.WriteAllText(botPath, "version: 12\nprefix: ~\n");
            Assert.That(Bot().Data.Prefix, Is.EqualTo("~"));
            Assert.That(Bot().Data.Prefix, Is.EqualTo("~"));

            // Only an explicit false lets other bots in.
            System.IO.File.WriteAllText(botPath, "version: 15\nprefix: .\n");
            var ignoresWithoutLine = Bot().Data.IgnoreOtherBots;
            System.IO.File.Delete(botPath);
            var ignoresWithoutFile = Bot().Data.IgnoreOtherBots;
            System.IO.File.WriteAllText(botPath, "version: 15\nprefix: .\nignoreOtherBots: false\n");
            Assert.That((ignoresWithoutLine, ignoresWithoutFile, Bot().Data.IgnoreOtherBots), Is.EqualTo((true, true, false)));

            // Both bot types start with text which is not a link, put bad and missing pictures back to the stock links,
            // and keep an empty optional list. Only the self-hosted bot keeps the http link.
            System.IO.File.WriteAllText(imagesPath,
                "version: 11\nxp:\n  bg: http://example.com/bg.png\nslots:\n  bg: images/bg.png\ndice:\n  - https://example.com/0.png\n"
                + "currency: []\nwaifu:\n  hug: []\n  kiss:\n    - ~\n");
            string[] imageProps = ["xp.bg", "slots.bg", "coins.heads", "waifu.hug", "currency"];
            const string stockSlotBg = "https://cdn.nadeko.bot/slots/slots_bg.png";
            const string stockHeads = "https://cdn.nadeko.bot/coins/heads3.png";

            var managedImages = new ImagesConfig(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(true));
            Assert.That(imageProps.Select(managedImages.GetSetting),
                Is.EqualTo(new[] { "https://cdn.nadeko.bot/other/xp/bg6_mini.png", stockSlotBg, stockHeads, "", "" }));

            var selfHostedImages = new ImagesConfig(new YamlSeria(), Substitute.For<IPubSub>(), new BotPolicy(false));
            Assert.That(imageProps.Select(selfHostedImages.GetSetting),
                Is.EqualTo(new[] { "http://example.com/bg.png", stockSlotBg, stockHeads, "", "" }));

            foreach (var loaded in new[] { managedImages, selfHostedImages })
            {
                var dice = loaded.GetSetting("dice")!.Split('\n');
                Assert.That((dice.Length, dice[9]), Is.EqualTo((10, "https://cdn.nadeko.bot/other/dice/9.png")));
                Assert.That(loaded.GetSetting("waifu.kiss"), Does.StartWith("https://cdn.nadeko.bot/w/kiss/kiss_0.gif\n"));
            }

            Assert.That(selfHostedImages.SetSetting("xp.bg", "file:///srv/bg.png"), Is.True);
        }
        finally
        {
            System.IO.File.Delete(path);
            if (botBackup is null)
                System.IO.File.Delete(botPath);
            else
                System.IO.File.WriteAllText(botPath, botBackup);

            System.IO.File.WriteAllText(imagesPath, imagesBackup);
        }
    }

    public sealed class LimitedConfig
    {
        public int Version { get; set; } = 1;
        public int Limit { get; set; } = 10;
        public int Percent { get; set; } = 50;
        public int Size { get; set; } = 10;
        public string Name { get; set; } = "default";
        public string Title { get; set; } = "title";
    }

    private sealed class LimitedConfigService : ConfigServiceBase<LimitedConfig>
    {
        public override string Name
            => "limited";

        public LimitedConfigService(string path, BotPolicy policy)
            : base(path, new YamlSeria(), Substitute.For<IPubSub>(), new("config.limited.updated"), policy)
        {
            AddNumberProp("limit", static c => c.Limit, static (c, v) => c.Limit = v, int.TryParse,
                ConfigPrinters.ToString, null, min: 1, max: 100);
            AddNumberProp("percent", static c => c.Percent, static (c, v) => c.Percent = v, int.TryParse,
                ConfigPrinters.ToString, null, min: 0, max: 100, strict: true);
            AddNumberProp("size", static c => c.Size, static (c, v) => c.Size = v, int.TryParse,
                ConfigPrinters.ToString, null, min: 1, max: null, clamp: true);
            AddTextProp("name", static c => c.Name, static (c, v) => c.Name = v, maxLength: 8);
            AddTextProp("title", static c => c.Title, static (c, v) => c.Title = v, maxLength: 8, required: true);
        }
    }
}
