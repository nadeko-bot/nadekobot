using NadekoBot.Common.Configs;

namespace NadekoBot.Services;

public sealed class ImagesConfig : ConfigServiceBase<ImageUrls>
{
    private const string PATH = "data/images.yml";

    // .slot rolls 0 to 6 and .roll draws the digits 0 to 9, each as a position in its list.
    public const int SLOT_SYMBOLS = 7;
    public const int DICE_FACES = 10;
    public const int MAX_LINKS = 50;

    private static readonly TypedKey<ImageUrls> _changeKey =
        new("config.images.updated");

    public override string Name
        => "images";

    public ImagesConfig(IConfigSeria serializer, IPubSub pubSub, BotPolicy policy)
        : base(PATH, serializer, pubSub, _changeKey, policy)
    {
        AddImageProp("xp.bg",
            static c => c.Xp?.Bg,
            static (c, v) => (c.Xp ??= new()).Bg = v,
            "Background picture of the .xp card");

        AddImageProp("slots.bg",
            static c => c.Slots?.Bg,
            static (c, v) => (c.Slots ??= new()).Bg = v,
            "Background picture of .slot");

        AddImageListProp("slots.emojis",
            static c => c.Slots?.Emojis,
            static (c, v) => (c.Slots ??= new()).Emojis = v,
            SLOT_SYMBOLS,
            SLOT_SYMBOLS,
            "The 7 symbol pictures of .slot, in order");

        AddImageListProp("dice",
            static c => c.Dice,
            static (c, v) => c.Dice = v,
            DICE_FACES,
            DICE_FACES,
            "Pictures of the digits 0 to 9 for .roll, in order");

        AddImageListProp("coins.heads",
            static c => c.Coins?.Heads,
            static (c, v) => (c.Coins ??= new()).Heads = v,
            1,
            MAX_LINKS,
            "Heads pictures of .flip and .betflip. The bot picks one at random");

        AddImageListProp("coins.tails",
            static c => c.Coins?.Tails,
            static (c, v) => (c.Coins ??= new()).Tails = v,
            1,
            MAX_LINKS,
            "Tails pictures of .flip and .betflip. The bot picks one at random");

        AddImageListProp("currency",
            static c => c.Currency,
            static (c, v) => c.Currency = v,
            0,
            MAX_LINKS,
            "Pictures of planted currency and of currency from .fish. The bot picks one at random. An empty list shows no picture");

        AddImageListProp("waifu.hug",
            static c => c.Waifu?.Hug,
            static (c, v) => (c.Waifu ??= new()).Hug = v,
            0,
            MAX_LINKS,
            "Pictures of .hug. The bot picks one at random. An empty list shows no picture");

        AddImageListProp("waifu.kiss",
            static c => c.Waifu?.Kiss,
            static (c, v) => (c.Waifu ??= new()).Kiss = v,
            0,
            MAX_LINKS,
            "Pictures of .kiss. The bot picks one at random. An empty list shows no picture");

        AddImageListProp("waifu.pat",
            static c => c.Waifu?.Pat,
            static (c, v) => (c.Waifu ??= new()).Pat = v,
            0,
            MAX_LINKS,
            "Pictures of .pat. The bot picks one at random. An empty list shows no picture");

        AddImageListProp("waifu.nom",
            static c => c.Waifu?.Nom,
            static (c, v) => (c.Waifu ??= new()).Nom = v,
            0,
            MAX_LINKS,
            "Pictures of .nom. The bot picks one at random. An empty list shows no picture");

        Migrate();
    }

    private void Migrate()
    {
        if (Data.Version < 10)
        {
            ModifyConfig(c =>
            {
                if(c.Xp.Bg.ToString().Contains("cdn.nadeko.bot"))
                    c.Xp.Bg = new("https://cdn.nadeko.bot/xp/bgs/v6.png");
                c.Version = 10;
            });
        }

        if (Data.Version < 11)
        {
            ModifyConfig(c =>
            {
                c.Waifu = new();
                c.Version = 11;
            });
        }
    }
}
