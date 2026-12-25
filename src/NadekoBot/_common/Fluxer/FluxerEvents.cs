using System.Text.Json;
using System.Text.Json.Nodes;

namespace NadekoBot.Common.Fluxer;

/// <summary>
/// Changes gateway messages between the formats of Fluxer and Discord.
/// One instance belongs to one client and lives longer than a connection. The receive loop is its only reader.
/// </summary>
public sealed class FluxerEvents(FluxerJson json)
{
    // Discord.Net reads the sequence number of this event and does nothing else with it.
    private const string IGNORED_EVENT = "GUILD_SYNC";

    private readonly Dictionary<ulong, GuildParts> _guilds = [];
    private readonly HashSet<ulong> _unavailable = [];
    private readonly Dictionary<ulong, JsonObject> _users = [];
    private readonly HashSet<ulong> _privateChannels = [];
    private (ulong GuildId, TimeSpan Wait)? _refusedMembers;
    private volatile string? _identify;
    private volatile string? _presence;
    private volatile bool _wantsFreshSession;

    /// <summary>The next connection starts a new session instead of the old one, so Discord.Net fills its cache again.</summary>
    public void ForgetSession()
        => _wantsFreshSession = true;

    /// <summary>Returns the frames for Discord.Net. Only the last one of an event has the sequence number.</summary>
    public IReadOnlyList<string> ToBot(string frame)
    {
        if (JsonNode.Parse(frame) is not JsonObject msg)
            return [];

        var op = msg["op"]?.GetValue<int>() ?? -1;
        if (op == 12)
        {
            Log.Warning("Fluxer reported a gateway error: {Code}", FluxerErrors.CodeOf(msg["d"]));
            return [];
        }

        if (op != 0)
            return [frame];

        var type = msg["t"]?.ToString() ?? string.Empty;
        var seq = msg["s"]?.DeepClone();
        var data = msg["d"];
        msg.Remove("d");

        List<(string Type, JsonNode? Data)> events;
        try
        {
            events = TranslateEvent(type, data);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException or KeyNotFoundException)
        {
            // The text of the exception can hold a part of the event.
            Log.Warning("Could not read the Fluxer event {EventType}: {ErrorType}", type, ex.GetType().Name);
            events = [];
        }

        if (events.Count == 0)
            events = [(IGNORED_EVENT, new JsonObject())];

        var frames = new string[events.Count];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = FluxerJson.Write(new JsonObject
            {
                ["op"] = 0,
                ["t"] = events[i].Type,
                ["s"] = i == frames.Length - 1 ? seq : null,
                ["d"] = events[i].Data
            });
        }

        return frames;
    }

    /// <summary>Fluxer gives the member list of a server once in 30 seconds. Discord.Net does not ask again.</summary>
    public (string Request, TimeSpan Wait)? TakeRefusedMemberRequest()
    {
        if (_refusedMembers is not { } refused)
            return null;

        _refusedMembers = null;
        var request = new JsonObject
        {
            ["op"] = 8,
            ["d"] = new JsonObject
            {
                ["guild_id"] = FluxerJson.Text(refused.GuildId),
                ["query"] = string.Empty,
                ["limit"] = 0
            }
        };
        return (FluxerJson.Write(request), refused.Wait);
    }

    public string ToFluxer(string frame)
    {
        if (JsonNode.Parse(frame) is not JsonObject msg || msg["d"] is not JsonObject data)
            return frame;

        var op = msg["op"]?.GetValue<int>();
        if (op == 6 && _wantsFreshSession && _identify is { } identify)
        {
            // Discord.Net sends the presence only when it changes.
            if (_presence is not { } presence)
                return identify;

            var fresh = JsonNode.Parse(identify)!.AsObject();
            fresh["d"]!["presence"] = JsonNode.Parse(presence);
            return FluxerJson.Write(fresh);
        }

        switch (op)
        {
            case 2:
                if (data["properties"] is JsonObject props)
                {
                    foreach (var name in new[] { "os", "browser", "device" })
                    {
                        if (props["$" + name] is { } value)
                        {
                            props.Remove("$" + name);
                            props[name] = value;
                        }
                    }

                    props.TryAdd("os", Environment.OSVersion.Platform.ToString());
                    props.TryAdd("browser", "Discord.Net");
                    props.TryAdd("device", "Discord.Net");
                }

                data.Remove("intents");
                if (data["presence"] is JsonObject presence)
                    FixPresence(presence);
                break;
            case 3:
                FixPresence(data);
                break;
            case 8:
                if (data["guild_id"] is JsonArray { Count: > 0 } guilds && FluxerJson.TryReadId(guilds[0], out var guildId))
                    data["guild_id"] = FluxerJson.Text(guildId);
                break;
        }

        json.ToFluxer(data);
        var text = FluxerJson.Write(msg);
        if (op == 2)
            _identify = text;
        else if (op == 3)
            _presence = FluxerJson.Write(data);

        return text;
    }

    private List<(string, JsonNode?)> TranslateEvent(string type, JsonNode? data)
    {
        if (data is not JsonObject d)
            return [(type, data)];

        if (type == "GUILD_CREATE" && d["properties"] is JsonObject properties)
        {
            d.Remove("properties");
            foreach (var (key, value) in properties.ToArray())
            {
                properties.Remove(key);
                d.TryAdd(key, value);
            }
        }

        json.ToBot(d);
        FillUsers(d);

        switch (type)
        {
            case "READY":
                return Ready(d);
            case "GUILD_CREATE":
                return GuildCreate(d);
            case "GUILD_UPDATE":
                if (FluxerJson.TryReadId(d["id"], out var updated) && _guilds.TryGetValue(updated, out var parts))
                    parts.CopyMissingTo(d);
                return [(type, d)];
            case "GUILD_DELETE":
                if (FluxerJson.TryReadId(d["id"], out var deleted))
                {
                    if (IsTrue(d["unavailable"]))
                    {
                        if (!_unavailable.Add(deleted))
                            return [];
                    }
                    else
                    {
                        _unavailable.Remove(deleted);
                        _guilds.Remove(deleted);
                    }
                }

                return [(type, d)];
            case "GUILD_ROLE_CREATE" or "GUILD_ROLE_UPDATE":
                if (Guild(d) is { } changed && d["role"] is JsonObject role)
                    changed.SetRole(role);
                return [(type, d)];
            case "GUILD_ROLE_DELETE":
                if (Guild(d) is { } reduced && FluxerJson.TryReadId(d["role_id"], out var roleId))
                    reduced.RemoveRole(roleId);
                return [(type, d)];
            case "GUILD_ROLE_UPDATE_BULK":
                return Split(d, "roles", "GUILD_ROLE_UPDATE",
                    item =>
                    {
                        Guild(d)?.SetRole(item);
                        return new() { ["guild_id"] = d["guild_id"]?.DeepClone(), ["role"] = item.DeepClone() };
                    });
            case "GUILD_EMOJIS_UPDATE":
                if (Guild(d) is { } withEmojis)
                    withEmojis.Emojis = d["emojis"]?.DeepClone();
                return [(type, d)];
            case "GUILD_STICKERS_UPDATE":
                if (Guild(d) is { } withStickers)
                    withStickers.Stickers = d["stickers"]?.DeepClone();
                return [(type, d)];
            case "CHANNEL_UPDATE_BULK":
                return Split(d, "channels", "CHANNEL_UPDATE",
                    item =>
                    {
                        var channel = item.DeepClone().AsObject();
                        if (d["guild_id"] is { } guildId)
                            channel.TryAdd("guild_id", guildId.DeepClone());
                        return channel;
                    });
            case "CHANNEL_CREATE":
                if (d["guild_id"] is null && FluxerJson.TryReadId(d["id"], out var opened))
                    _privateChannels.Add(opened);
                return [(type, d)];
            case "MESSAGE_CREATE":
                return MessageCreate(d);
            case "GUILD_AUDIT_LOG_ENTRY_CREATE":
                // Discord.Net cannot read all the actions of Fluxer. The bot uses only the kick.
                return d["action_type"]?.GetValue<int>() == (int)ActionType.Kick ? [(type, d)] : [];
            case "RATE_LIMITED":
                var seconds = d["retry_after"] is JsonValue after && after.TryGetValue(out double value) ? Math.Clamp(value, 1, 60) : 30;
                if (d["opcode"]?.GetValue<int>() == 8 && FluxerJson.TryReadId(d["meta"]?["guild_id"], out var refusedId))
                    _refusedMembers = (refusedId, TimeSpan.FromSeconds(seconds));
                else
                    Log.Warning("Fluxer refused a gateway command. It accepts the next one in {Seconds} s", seconds);
                return [];
            default:
                return [(type, d)];
        }
    }

    // Discord.Net drops a private message when its author is not the member that it knows in the channel.
    // This is so for a member who linked the account in this session, so it must forget the channel first.
    private List<(string, JsonNode?)> MessageCreate(JsonObject d)
    {
        if (d["guild_id"] is null
            && !IsTrue(d["author"]?["bot"])
            && FluxerJson.TryReadId(d["author"]?["id"], out var authorId)
            && FluxerJson.TryReadId(d["channel_id"], out var channelId))
        {
            if (FluxerIdMap.IsFluxer(authorId))
                _privateChannels.Add(channelId);
            else if (_privateChannels.Remove(channelId))
            {
                return
                [
                    ("CHANNEL_DELETE", new JsonObject { ["id"] = FluxerJson.Text(channelId), ["type"] = (int)ChannelType.DM }),
                    ("MESSAGE_CREATE", d)
                ];
            }
        }

        return [("MESSAGE_CREATE", d)];
    }

    private List<(string, JsonNode?)> Ready(JsonObject d)
    {
        _wantsFreshSession = false;
        _guilds.Clear();
        _unavailable.Clear();
        _privateChannels.Clear();
        d.TryAdd("application", new JsonObject
        {
            ["id"] = d["user"]?["id"]?.DeepClone(),
            ["flags"] = 0
        });

        // Discord.Net stops for good when it cannot read a private channel in this event.
        d["private_channels"] = new JsonArray();

        if (d["guilds"] is JsonArray guilds)
        {
            foreach (var guild in guilds)
            {
                if (FluxerJson.TryReadId(guild?["id"], out var id))
                    _unavailable.Add(id);
            }
        }

        return [("READY", d)];
    }

    private List<(string, JsonNode?)> GuildCreate(JsonObject d)
    {
        if (!FluxerJson.TryReadId(d["id"], out var id))
            return [];

        if (IsTrue(d["unavailable"]))
        {
            _unavailable.Add(id);
            return [("GUILD_DELETE", new JsonObject { ["id"] = FluxerJson.Text(id), ["unavailable"] = true })];
        }

        // Without this field, Discord.Net reports that the bot joined the server.
        d.Remove("unavailable");
        if (_unavailable.Remove(id))
            d["unavailable"] = false;

        foreach (var list in new[] { "roles", "emojis", "stickers", "channels", "threads", "members", "presences", "voice_states", "stage_instances", "guild_scheduled_events", "features" })
        {
            if (d[list] is not JsonArray)
                d[list] = new JsonArray();
        }

        // These channel types do not exist on Discord, and one of them loses the whole server.
        var channels = d["channels"]!.AsArray();
        for (var i = channels.Count - 1; i >= 0; i--)
        {
            if (channels[i]?["type"]?.GetValue<int>() is null or >= 900)
                channels.RemoveAt(i);
        }

        _guilds[id] = new()
        {
            Roles = d["roles"]!.DeepClone().AsArray(),
            Emojis = d["emojis"]!.DeepClone(),
            Stickers = d["stickers"]!.DeepClone()
        };

        return [("GUILD_CREATE", d)];
    }

    private GuildParts? Guild(JsonObject d)
        => FluxerJson.TryReadId(d["guild_id"], out var id) ? _guilds.GetValueOrDefault(id) : null;

    private static List<(string, JsonNode?)> Split(JsonObject d, string list, string type, Func<JsonObject, JsonObject> create)
        => (d[list] as JsonArray)?.OfType<JsonObject>().Select(x => (type, (JsonNode?)create(x))).ToList() ?? [];

    private static bool IsTrue(JsonNode? node)
        => node is JsonValue value && value.TryGetValue(out bool result) && result;

    // Fluxer sends some users with only an id. Discord.Net then has a member without a name.
    private void FillUsers(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray list:
                foreach (var item in list)
                    FillUsers(item);
                break;
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (key is "user" or "author" && value is JsonObject user)
                        FillUser(user);
                    else if (value is not JsonValue)
                        FillUsers(value);
                }

                break;
        }
    }

    private void FillUser(JsonObject user)
    {
        if (!FluxerJson.TryReadId(user["id"], out var id))
            return;

        if (user.ContainsKey("username"))
        {
            _users[id] = user.DeepClone().AsObject();
            return;
        }

        if (!_users.TryGetValue(id, out var known))
            return;

        foreach (var (key, value) in known)
            user.TryAdd(key, value?.DeepClone());
    }

    private static void FixPresence(JsonObject presence)
    {
        var activity = (presence["activities"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() ?? presence["game"] as JsonObject;
        var text = activity?["state"]?.ToString() is { Length: > 0 } state ? state : activity?["name"]?.ToString();
        presence.Remove("activities");
        presence.Remove("game");
        presence.Remove("since");
        presence["custom_status"] = string.IsNullOrWhiteSpace(text)
            ? null
            : new JsonObject { ["text"] = text.Length > 128 ? text[..128] : text };
    }

    public sealed class GuildParts
    {
        public JsonArray Roles { get; init; } = [];
        public JsonNode? Emojis { get; set; }
        public JsonNode? Stickers { get; set; }

        public void SetRole(JsonObject role)
        {
            if (!FluxerJson.TryReadId(role["id"], out var id))
                return;

            RemoveRole(id);
            Roles.Add(role.DeepClone());
        }

        public void RemoveRole(ulong id)
        {
            for (var i = Roles.Count - 1; i >= 0; i--)
            {
                if (FluxerJson.TryReadId(Roles[i]?["id"], out var other) && other == id)
                    Roles.RemoveAt(i);
            }
        }

        // Discord.Net empties its lists when they are missing.
        public void CopyMissingTo(JsonObject guild)
        {
            guild.TryAdd("roles", Roles.DeepClone());
            guild.TryAdd("emojis", Emojis?.DeepClone() ?? new JsonArray());
            guild.TryAdd("stickers", Stickers?.DeepClone() ?? new JsonArray());
        }
    }
}
