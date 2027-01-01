using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Discord.Net.Rest;

namespace NadekoBot.Common.Fluxer;

// The requests which Fluxer has in another form.
public sealed partial class FluxerRestClient
{
    private const string BODY_PART = "payload_json";
    private const string EMPTY_BODY = "{}";
    private const string EMOJI_STYLE = "%EF%B8%8F";
    private const int MAX_STICKER_TAGS = 10;
    private const string SPOILER_NAME = "SPOILER_";
    private const int SPOILER_FLAG = 1 << 3;

    /// <summary>As the reason of a request for one user, this also asks for the banner. Fluxer never gets this text.</summary>
    public const string WITH_BANNER = "nadeko:with-banner";

    // Fluxer has no request for one role.
    private async Task<RestResponse> GetRoleAsync(string guildId, string roleId, CancellationToken cancel)
    {
        var list = await SendAsync("GET", $"guilds/{guildId}/roles", cancel);
        if (list.StatusCode != HttpStatusCode.OK || JsonNode.Parse(list.Stream) is not JsonArray roles)
            return list;

        var wanted = ids.ToBot(ulong.Parse(roleId, CultureInfo.InvariantCulture));
        var role = roles.FirstOrDefault(x => FluxerJson.TryReadId(x?["id"], out var id) && id == wanted);
        return role is null
            ? new(HttpStatusCode.NotFound,
                list.Headers,
                Body(new JsonObject { ["code"] = (int)DiscordErrorCode.UnknownRole, ["message"] = "Unknown role" }))
            : new(HttpStatusCode.OK, list.Headers, Body(role));
    }

    // Fluxer has the banner only in the profile.
    private async Task<RestResponse> GetUserWithBannerAsync(string path, CancellationToken cancel)
    {
        var found = await SendAsync("GET", $"{path}/profile", cancel);
        if (found.StatusCode != HttpStatusCode.OK || JsonNode.Parse(found.Stream) is not { } profile || profile["user"] is not JsonObject user)
            return found;

        user["banner"] = profile["user_profile"]?["banner"]?.DeepClone();
        return new(HttpStatusCode.OK, found.Headers, Body(user));
    }

    // Fluxer drops the bio and the banner without an error when the bot may not have its own ones in a server.
    private async Task<RestResponse> CheckOwnProfileAsync(string guildId, string body, RestResponse response, CancellationToken cancel)
    {
        var change = JsonNode.Parse(body);
        var member = JsonNode.Parse(response.Stream);
        response.Stream.Position = 0;

        var isDropped = HasText(change?["banner"]) && !HasText(member?["banner"]);
        if (!isDropped && HasText(change?["bio"]) && FluxerJson.TryReadId(member?["user"]?["id"], out var ownId))
        {
            // The answer to a change has no bio.
            var found = await SendAsync("GET", $"users/{ownId}/profile?guild_id={guildId}", cancel);
            isDropped = found.StatusCode == HttpStatusCode.OK
                        && !IsSameText(change?["bio"], JsonNode.Parse(found.Stream)?["guild_member_profile"]?["bio"]);
        }

        return isDropped
            ? new(HttpStatusCode.BadRequest,
                response.Headers,
                Body(new JsonObject { ["code"] = 0, ["message"] = "Fluxer ignored the bio or the banner" }))
            : response;
    }

    // Fluxer can change the spaces and the special characters of a text.
    private static bool IsSameText(JsonNode? wanted, JsonNode? saved)
        => HasText(saved) && string.Equals(LettersOf(wanted), LettersOf(saved), StringComparison.Ordinal);

    private static string LettersOf(JsonNode? text)
        => string.Concat((text?.ToString() ?? string.Empty).Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit));

    private static bool HasText(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0;

    private async Task<RestResponse> SearchMembersAsync(string guildId, string query, CancellationToken cancel)
    {
        var values = query.Split('&')
                          .Select(static x => x.Split('=', 2))
                          .Where(static x => x.Length == 2)
                          .ToDictionary(static x => x[0], static x => Uri.UnescapeDataString(x[1]), StringComparer.Ordinal);

        var limit = int.TryParse(values.GetValueOrDefault("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? Math.Clamp(number, 1, 100)
            : 100;
        var body = new JsonObject { ["query"] = values.GetValueOrDefault("query") ?? string.Empty, ["limit"] = limit };
        var found = await SendAsync("POST", $"guilds/{guildId}/members-search", FluxerJson.Write(body), cancel);
        if (found.StatusCode != HttpStatusCode.OK || JsonNode.Parse(found.Stream)?["members"] is not JsonArray hits)
            return found;

        var members = hits.OfType<JsonObject>().Select(static JsonNode (x) => ToMember(x)).ToArray();
        return new(HttpStatusCode.OK, found.Headers, Body(new JsonArray(members)));
    }

    private static JsonObject ToMember(JsonObject hit)
    {
        var user = new JsonObject { ["id"] = hit["user_id"]?.DeepClone() };
        foreach (var name in new[] { "username", "discriminator", "global_name" })
        {
            if (hit[name] is { } value)
                user[name] = value.DeepClone();
        }

        user["bot"] = hit["is_bot"]?.DeepClone() ?? false;

        var member = new JsonObject
        {
            ["user"] = user,
            ["roles"] = hit["role_ids"]?.DeepClone() ?? new JsonArray(),
            ["mute"] = false,
            ["deaf"] = false
        };
        if (hit["nickname"] is { } nick)
            member["nick"] = nick.DeepClone();
        if (hit["joined_at"] is JsonValue joined && joined.TryGetValue(out long seconds))
            member["joined_at"] = DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("O", CultureInfo.InvariantCulture);

        return member;
    }

    // Some emojis have an extra character for their style, and Fluxer refuses a part of them with it.
    private static async Task<RestResponse> SendReactionAsync(string path, Func<string, Task<RestResponse>> send)
    {
        var response = await send(path);
        return response.StatusCode == HttpStatusCode.BadRequest
               && path.Contains("/reactions/", StringComparison.Ordinal)
               && path.Contains(EMOJI_STYLE, StringComparison.OrdinalIgnoreCase)
            ? await send(path.Replace(EMOJI_STYLE, string.Empty, StringComparison.OrdinalIgnoreCase))
            : response;
    }

    // Fluxer takes the picture of a sticker as text in the body, not as a file.
    private static async Task<string> StickerBodyAsync(IReadOnlyDictionary<string, object> parts, CancellationToken cancel)
    {
        var tags = (parts.GetValueOrDefault("tags") as string ?? string.Empty)
                   .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Take(MAX_STICKER_TAGS)
                   .Select(static x => (JsonNode?)x)
                   .ToArray();

        var body = new JsonObject
        {
            ["name"] = parts.GetValueOrDefault("name") as string,
            ["description"] = parts.GetValueOrDefault("description") as string,
            ["tags"] = new JsonArray(tags)
        };
        if (parts.Values.Select(FileOf).FirstOrDefault(static x => x is not null) is { } file)
        {
            using var copy = new MemoryStream();
            await file.CopyToAsync(copy, cancel);
            body["image"] = "data:image/png;base64," + Convert.ToBase64String(copy.GetBuffer(), 0, (int)copy.Length);
        }

        return FluxerJson.Write(body);
    }

    // The type of Discord.Net which holds a file is not public.
    private static Stream? FileOf(object part)
        => part as Stream ?? part.GetType().GetProperty("Stream")?.GetValue(part) as Stream;

    // The body of the message names the files too, and the translator changes the ids there in the same way.
    private object WithFluxerFileName(object part)
    {
        var type = part.GetType();
        if (type.GetProperty("Filename")?.GetValue(part) is not string name)
            return part;

        var translated = ids.TextToFluxer(name);
        return translated == name
            ? part
            : Activator.CreateInstance(type, FileOf(part), translated, type.GetProperty("ContentType")?.GetValue(part))!;
    }

    // Discord reads the spoiler mark from the name of the file. Fluxer has a flag for it.
    private static void FixSpoilers(JsonObject msg)
    {
        if (msg["attachments"] is not JsonArray files)
            return;

        foreach (var item in files)
        {
            if (item is not JsonObject file || file["filename"]?.ToString().StartsWith(SPOILER_NAME, StringComparison.Ordinal) != true)
                continue;

            var flags = file["flags"] is JsonValue value && value.TryGetValue(out int number) ? number : 0;
            file["flags"] = flags | SPOILER_FLAG;
        }
    }

    private static void FixChange(string path, JsonObject change)
    {
        if (OneGuildRegex().IsMatch(path))
        {
            // Discord.Net sends the names of the pictures which the server has already, and Fluxer reads a name as a new picture.
            foreach (var name in new[] { "icon", "banner", "splash" })
            {
                if (change[name] is JsonValue value
                    && value.TryGetValue<string>(out var picture)
                    && !picture.StartsWith("data:", StringComparison.Ordinal))
                    change.Remove(name);
            }
        }
        else if (OneChannelRegex().IsMatch(path)
                 && change["nsfw"] is JsonValue nsfw
                 && nsfw.TryGetValue(out bool isNsfw)
                 && !isNsfw)
        {
            // Without this, the channel takes the setting of its category.
            change["nsfw_override"] = false;
        }
    }

    [GeneratedRegex("^guilds/([0-9]+)/roles/([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex OneRoleRegex();

    [GeneratedRegex(@"^guilds/([0-9]+)/members/search\?(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberSearchRegex();

    [GeneratedRegex("^guilds/[0-9]+/stickers$", RegexOptions.CultureInvariant)]
    private static partial Regex NewStickerRegex();

    [GeneratedRegex("^guilds/[0-9]+/bans/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex BanRegex();

    [GeneratedRegex("^guilds/[0-9]+/members/[0-9]+/roles/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberRoleRegex();

    [GeneratedRegex("^guilds/([0-9]+)/members/@me$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnMemberRegex();

    [GeneratedRegex("^users/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex OneUserRegex();

    [GeneratedRegex("^guilds/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex OneGuildRegex();

    [GeneratedRegex("^channels/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex OneChannelRegex();

    [GeneratedRegex("^channels/[0-9]+/messages/[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex MessageRegex();
}
