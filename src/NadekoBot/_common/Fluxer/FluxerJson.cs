using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NadekoBot.Common.Fluxer;

/// <summary>Changes the ids and the object shapes which differ between Fluxer and Discord, for events and answers.</summary>
public sealed class FluxerJson(FluxerIdMap ids)
{
    // The flags of an application which may use all privileged intents. Fluxer has no intents.
    private const long ALL_INTENT_FLAGS = (1L << 13) | (1L << 15) | (1L << 19);

    // The place of a file in a message is a number, and it is never as large as an id.
    private const ulong FIRST_ID = 1UL << 22;

    private const int MAX_ROLE_POSITION = 250;
    private const int ROLE_AGES = int.MaxValue / (MAX_ROLE_POSITION + 1);
    private static readonly DateTimeOffset _firstRole = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly FrozenSet<string> _notIds = new[]
    {
        "connection_id", "session_id", "answer_id"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> _idLists = new[]
    {
        "roles", "mention_roles", "users", "messages", "ids"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> _texts = new[]
    {
        "content", "description", "value", "title", "text", "name", "topic", "url"
    }.ToFrozenSet(StringComparer.Ordinal);

    // A member chooses these, and the bot can show them in a text.
    private static readonly FrozenSet<string> _names = new[]
    {
        "nick", "username", "global_name", "filename", "url"
    }.ToFrozenSet(StringComparer.Ordinal);

    // Discord sends null for these, and Discord.Net uses it to clear the value. It cannot read other nulls.
    private static readonly FrozenSet<string> _clearable = new[]
    {
        "nick", "avatar", "banner", "global_name", "communication_disabled_until", "channel_id", "parent_id", "topic",
        "icon", "splash", "premium_since", "emoji", "unicode_emoji", "edited_timestamp", "afk_channel_id",
        "system_channel_id", "rules_channel_id", "description", "rtc_region", "vanity_url_code", "last_message_id"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static string Write(JsonNode node)
        => node.ToJsonString(_writeOptions);

    public void ToBot(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray list:
                foreach (var item in list)
                    ToBot(item);
                break;
            case JsonObject obj:
                RemoveOtherNames(obj);
                FixShape(obj);
                foreach (var (key, value) in obj.ToArray())
                {
                    if (value is null)
                    {
                        if (!_clearable.Contains(key))
                            obj.Remove(key);
                    }
                    else if (value is JsonArray list && IsIdList(key))
                    {
                        MapList(list, ids.ToBot);
                        ToBot(list);
                    }
                    else if (value is not JsonValue leaf)
                    {
                        ToBot(value);
                    }
                    else if (IsId(key))
                    {
                        // Discord.Net reads a number as an id too, and without the prefix it would be an id of Discord.
                        var isText = leaf.TryGetValue<string>(out _);
                        if (TryReadId(leaf, out var id) && (isText || id >= FIRST_ID))
                            obj[key] = Text(ids.ToBot(id));
                        else if (isText && key == "target_id")
                            obj.Remove(key);
                    }
                    else if ((_names.Contains(key) || _texts.Contains(key)) && leaf.TryGetValue<string>(out var text))
                    {
                        var mapped = _names.Contains(key) ? ids.HideLinked(text) : ids.TextToBot(text);
                        if (!ReferenceEquals(mapped, text))
                            obj[key] = mapped;
                    }
                }

                break;
        }
    }

    public void ToFluxer(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray list:
                foreach (var item in list)
                    ToFluxer(item);
                break;
            case JsonObject obj:
                foreach (var (key, value) in obj.ToArray())
                {
                    if (value is JsonArray list && IsIdList(key))
                    {
                        MapList(list, ids.ToFluxer);
                        ToFluxer(list);
                    }
                    else if (value is JsonValue leaf)
                    {
                        if (IsId(key))
                        {
                            if (TryReadId(leaf, out var id))
                                obj[key] = Text(ids.ToFluxer(id));
                        }
                        else if ((_texts.Contains(key) || key is "icon_url" or "avatar_url" or "filename") && leaf.TryGetValue<string>(out var text))
                        {
                            var mapped = ids.TextToFluxer(text);
                            if (!ReferenceEquals(mapped, text))
                                obj[key] = mapped;
                        }
                    }
                    else
                    {
                        ToFluxer(value);
                    }
                }

                break;
        }
    }

    /// <summary>Discord.Net reads a name in capital letters too, so such an id would pass without its prefix.</summary>
    public static void RemoveOtherNames(JsonObject obj)
    {
        foreach (var (key, _) in obj.ToArray())
        {
            if (!Ascii.IsValid(key) || key.AsSpan().ContainsAnyInRange('A', 'Z'))
                obj.Remove(key);
        }
    }

    public static bool TryReadId(JsonNode? node, out ulong id)
    {
        id = 0;
        if (node is not JsonValue value)
            return false;

        return value.TryGetValue<string>(out var text)
            ? ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id)
            : value.TryGetValue(out id);
    }

    public static string Text(ulong id)
        => id.ToString(CultureInfo.InvariantCulture);

    private static bool IsId(string key)
        => key == "id" || (key.EndsWith("_id", StringComparison.Ordinal) && !_notIds.Contains(key));

    private static bool IsIdList(string key)
        => key.EndsWith("_ids", StringComparison.Ordinal) || _idLists.Contains(key);

    private static void MapList(JsonArray list, Func<ulong, ulong> map)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (TryReadId(list[i], out var id))
                list[i] = Text(map(id));
        }
    }

    // Discord.Net reads these without a check for a missing value, or with another type.
    private static void FixShape(JsonObject obj)
    {
        // Fluxer sends a number, and Discord.Net reads the text as hexadecimal.
        obj.Remove("banner_color");

        if (obj["reactions"] is JsonArray reactions)
        {
            foreach (var item in reactions)
            {
                if (item is not JsonObject reaction)
                    continue;

                reaction.TryAdd("count_details", new JsonObject
                {
                    ["normal"] = reaction["count"]?.DeepClone() ?? 0,
                    ["burst"] = 0
                });
                reaction.TryAdd("burst_colors", new JsonArray());
            }
        }

        if (obj.ContainsKey("author") && obj.ContainsKey("channel_id"))
            FixMessage(obj);

        if (obj.ContainsKey("owner_id") && obj.ContainsKey("verification_level"))
            FixGuild(obj);

        if (obj["tags"] is JsonArray tags)
        {
            obj["tags"] = string.Join(", ", tags.Select(static x => x?.ToString()));
            obj.TryAdd("type", 2);
            obj.TryAdd("format_type", FormatOf(obj));
            obj.TryAdd("available", true);
        }

        if (obj.ContainsKey("hoist") && obj["position"] is JsonValue place && place.TryGetValue(out int position) && TryReadId(obj["id"], out var roleId))
            obj["position"] = RolePosition(position, roleId);

        if (obj.ContainsKey("verify_key"))
            obj["flags"] = ALL_INTENT_FLAGS;
    }

    /// <summary>
    /// Fluxer gives each new role position 1, and the older one of two such roles is higher.
    /// The bot compares only the positions, so the age of the role becomes a part of it.
    /// </summary>
    public static int RolePosition(int position, ulong roleId)
    {
        if (position <= 0)
            return 0;

        var age = (SnowflakeUtils.FromSnowflake(FluxerIdMap.WithoutPrefix(roleId)) - _firstRole).TotalMinutes;
        return (Math.Min(position, MAX_ROLE_POSITION) * ROLE_AGES) + ROLE_AGES - 1 - (int)Math.Clamp(age, 0, ROLE_AGES - 1);
    }

    private static int FormatOf(JsonObject sticker)
        => (int)(sticker["animated"] is JsonValue value && value.TryGetValue(out bool isAnimated) && isAnimated
            ? StickerFormatType.Gif
            : StickerFormatType.Png);

    // Each server on Fluxer has these, and Discord.Net refuses to ask for them without their names.
    private static void FixGuild(JsonObject guild)
    {
        guild.TryAdd("preferred_locale", "en-US");
        if (guild["features"] is not JsonArray features)
            guild["features"] = features = [];

        var names = features.Select(static x => x?.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "ROLE_ICONS", "THREE_DAY_THREAD_ARCHIVE", "SEVEN_DAY_THREAD_ARCHIVE" })
        {
            if (names.Add(name))
                features.Add(name);
        }

        // Discord allows a banner from this level.
        guild.TryAdd("premium_tier", names.Contains("BANNER") ? 2 : 0);
    }

    private static void FixMessage(JsonObject msg)
    {
        FixFiles(msg);

        if (msg["mention_here"] is JsonValue here && here.TryGetValue(out bool isHere) && isHere)
            msg["mention_everyone"] = true;

        if (msg["thread"] is JsonObject)
        {
            var flags = msg["flags"] is JsonValue value && value.TryGetValue(out int number) ? number : 0;
            msg["flags"] = flags | (int)MessageFlags.HasThread;
        }

        // The results are missing in part while the poll is open.
        if (msg["poll"]?["results"] is JsonObject results)
            results["answer_counts"] ??= new JsonArray();

        if (msg["message_snapshots"] is not JsonArray snapshots)
            return;

        for (var i = 0; i < snapshots.Count; i++)
        {
            if (snapshots[i] is not JsonObject snapshot || snapshot.ContainsKey("message"))
                continue;

            // Fluxer sends only the ids of the members, and Discord.Net expects the members.
            snapshot.Remove("mentions");
            FixFiles(snapshot);
            snapshots[i] = new JsonObject { ["message"] = snapshot.DeepClone() };
        }
    }

    private static void FixFiles(JsonObject msg)
    {
        if (msg["stickers"] is JsonArray stickers)
        {
            msg.Remove("stickers");
            foreach (var item in stickers)
            {
                if (item is JsonObject sticker)
                    sticker.TryAdd("format_type", FormatOf(sticker));
            }

            msg["sticker_items"] = stickers;
        }

        if (msg["attachments"] is not JsonArray files)
            return;

        foreach (var item in files)
        {
            if (item is JsonObject file && file["duration"] is { } duration)
            {
                file.Remove("duration");
                file["duration_secs"] = duration;
            }
        }
    }
}
