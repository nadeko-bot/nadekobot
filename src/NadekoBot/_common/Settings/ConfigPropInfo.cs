namespace NadekoBot.Services;

public enum ConfigPropType
{
    Text,
    Number,
    Decimal,
    Switch,
    Color,
    Choice,
    Language,
    Timezone,
    Image,
    ImageList
}

// Min and Max are inclusive. For an image list they count the links, and MaxLength limits each link.
public sealed record ConfigPropInfo(
    ConfigPropType Type,
    double? Min = null,
    double? Max = null,
    int? MaxLength = null,
    IReadOnlyList<string>? Options = null);
