#nullable disable
using NadekoBot.Common.Yml;

namespace NadekoBot.Common;

// The defaults are the links of data/images.yml. Both bot types put a missing or bad file value back to them.
public sealed class ImageUrls
{
    private const string CDN = "https://cdn.nadeko.bot/";

    [Comment("DO NOT CHANGE THE VERSION MANUALLY")]
    public int Version { get; set; } = 11;

    public CoinData Coins { get; set; } = new();
    public Uri[] Currency { get; set; } = Numbered("other/currency/", 0, 3, ".jpg");
    public Uri[] Dice { get; set; } = Numbered("other/dice/", 0, 10, ".png");
    public XpData Xp { get; set; } = new();

    public SlotData Slots { get; set; } = new();

    public class SlotData
    {
        public Uri[] Emojis { get; set; } = Numbered("slots/", 10, 7, ".png");
        public Uri Bg { get; set; } = new(CDN + "slots/slots_bg.png");
    }

    public class CoinData
    {
        public Uri[] Heads { get; set; } = [new(CDN + "coins/heads3.png")];
        public Uri[] Tails { get; set; } = [new(CDN + "coins/tails3.png")];
    }

    public class XpData
    {
        public Uri Bg { get; set; } = new(CDN + "other/xp/bg6_mini.png");
    }

    public WaifuActionData Waifu { get; set; } = new();

    public class WaifuActionData
    {
        public Uri[] Hug { get; set; } = Numbered("w/hug/hug_", 0, 20, ".gif");
        public Uri[] Kiss { get; set; } = Numbered("w/kiss/kiss_", 0, 20, ".gif");
        public Uri[] Pat { get; set; } = Numbered("w/pat/pat_", 0, 20, ".gif");
        public Uri[] Nom { get; set; } = Numbered("w/nom/nom_", 0, 20, ".gif");
    }

    private static Uri[] Numbered(string path, int first, int count, string extension)
    {
        var links = new Uri[count];
        for (var i = 0; i < count; i++)
            links[i] = new($"{CDN}{path}{first + i}{extension}");

        return links;
    }
}
