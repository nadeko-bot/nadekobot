#nullable disable
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace NadekoBot.Common.Yml;

public class UriConverter : IYamlTypeConverter
{
    public bool Accepts(Type type)
        => type == typeof(Uri);

    // A bad link reads as null, and the load check of the config puts the default back, so it does not stop the bot.
    public object ReadYaml(IParser parser, Type type)
    {
        var scalar = parser.Consume<Scalar>();
        if (Uri.TryCreate(scalar.Value, UriKind.Absolute, out var result))
            return result;

        if (scalar.Value.Length > 0
            && scalar.Value != "~"
            && !scalar.Value.Equals("null", StringComparison.OrdinalIgnoreCase))
            Log.Warning("{Text} is not a link", scalar.Value);

        return null;
    }

    public void WriteYaml(IEmitter emitter, object value, Type type)
        => emitter.Emit(new Scalar(value is Uri uri ? uri.ToString() : ""));
}
