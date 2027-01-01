using System.Collections.Frozen;
using System.Net;
using System.Text.Json.Nodes;

namespace NadekoBot.Common.Fluxer;

/// <summary>Fluxer sends error codes as text and field errors as a list. Discord.Net reads only the format of Discord.</summary>
public static class FluxerErrors
{
    private static readonly FrozenDictionary<string, (int Code, HttpStatusCode? Status)> _codes =
        new Dictionary<string, (int, HttpStatusCode?)>(StringComparer.Ordinal)
        {
            ["CANNOT_SEND_MESSAGES_TO_USER"] = (50007, HttpStatusCode.Forbidden),
            ["DIRECT_MESSAGES_DISABLED"] = (50007, HttpStatusCode.Forbidden),
            ["COMMUNITY_MEMBER_DMS_DISABLED"] = (50007, HttpStatusCode.Forbidden),
            ["MISSING_PERMISSIONS"] = (50013, null),
            ["COMMUNICATION_DISABLED"] = (50013, null),
            ["MISSING_ACCESS"] = (50001, null),
            ["ACCESS_DENIED"] = (50001, null),
            ["UNKNOWN_CHANNEL"] = (10003, null),
            ["UNKNOWN_GUILD"] = (10004, null),
            ["UNKNOWN_MEMBER"] = (10007, null),
            ["UNKNOWN_MESSAGE"] = (10008, null),
            ["UNKNOWN_ROLE"] = (10011, null),
            ["UNKNOWN_USER"] = (10013, null),
            ["UNKNOWN_EMOJI"] = (10014, null),
            ["UNKNOWN_WEBHOOK"] = (10015, null),
            ["SLOWMODE_RATE_LIMITED"] = (20016, null),
            ["MAX_EMOJIS"] = (30008, null),
            ["MAX_REACTIONS"] = (30010, null),
            ["FILE_SIZE_TOO_LARGE"] = (40005, HttpStatusCode.RequestEntityTooLarge),
            ["USER_NOT_IN_VOICE"] = (40032, null),
            ["MESSAGE_ALREADY_CROSSPOSTED"] = (40033, null),
            ["CANNOT_EXECUTE_ON_DM"] = (50003, null),
            ["CANNOT_EDIT_OTHER_USER_MESSAGE"] = (50005, null),
            ["CANNOT_SEND_EMPTY_MESSAGE"] = (50006, null),
            ["INVALID_FORM_BODY"] = (50035, null),
            ["TWO_FACTOR_REQUIRED"] = (60003, HttpStatusCode.Forbidden)
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static string? CodeOf(JsonNode? body)
        => body is JsonObject obj && obj["code"] is JsonValue value && value.TryGetValue<string>(out var code) ? code : null;

    public static (HttpStatusCode Status, JsonObject Body) ToDiscord(HttpStatusCode status, JsonNode? body)
    {
        var code = CodeOf(body);
        var message = body is JsonObject source && source["message"] is JsonValue text && text.TryGetValue<string>(out var t) ? t : null;
        var result = new JsonObject
        {
            ["code"] = 0,
            // The text code stays in the log, also when it has no Discord number.
            ["message"] = code is null ? message ?? status.ToString() : $"{message} ({code})"
        };

        if (code is null)
            return (status, result);

        if (_codes.TryGetValue(code, out var known))
        {
            result["code"] = known.Code;
            status = known.Status ?? status;
        }

        if (body is JsonObject obj && obj["errors"] is JsonArray errors)
        {
            if (errors.Any(static x => CodeOf(x) is "CUSTOM_EMOJI_NOT_FOUND" or "NOT_A_VALID_UNICODE_EMOJI"))
                result["code"] = 10014;

            result["errors"] = Nest(errors);
        }

        return (status, result);
    }

    private static JsonObject Nest(JsonArray errors)
    {
        var root = new JsonObject();
        foreach (var item in errors)
        {
            if (item is not JsonObject error)
                continue;

            var node = root;
            foreach (var part in (error["path"]?.ToString() ?? string.Empty).Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (node[part] is not JsonObject next)
                    node[part] = next = new();

                node = next;
            }

            if (node["_errors"] is not JsonArray list)
                node["_errors"] = list = new();

            list.Add(new JsonObject
            {
                ["code"] = error["code"]?.ToString(),
                ["message"] = error["message"]?.ToString()
            });
        }

        return root;
    }
}
