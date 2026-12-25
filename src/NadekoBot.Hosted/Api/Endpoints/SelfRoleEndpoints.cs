using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration.Services;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace NadekoBot.Hosted.Endpoints;

// The roles which members take with .iam: the groups of .sar and .sar autodel.
public static class SelfRoleEndpoints
{
    public static RouteGroupBuilder MapSelfRoleEndpoints(this RouteGroupBuilder guild)
    {
        guild.MapGet("/self-roles", GetSelfRoles);
        guild.MapPut("/self-roles", SetSelfRoles);
        return guild;
    }

    private static async Task<IResult> GetSelfRoles(GuildRef guild, SelfAssignedRolesService sar)
        => Results.Json(await ReadAsync(guild.Id, sar), ApiJsonContext.Default.SelfRolesDto);

    private static async Task<IResult> SetSelfRoles(GuildRef guildRef, SetSelfRolesRequest body, SelfAssignedRolesService sar)
    {
        var guild = guildRef.Guild;
        if (guild.CurrentUser is not { } bot)
            return ApiErrors.NotReady;

        var saved = new HashSet<ulong>();
        foreach (var group in await sar.GetSarsAsync(guild.Id))
        {
            foreach (var role in group.Roles)
                saved.Add(role.RoleId);
        }

        if (Check(new SocketHealthGuild(guild, bot), body, saved, sar.GetAutoDelete(guild.Id), out var groups) is { } error)
            return error;

        await sar.ReplaceAsync(guild.Id, body.AutoDelete, groups);
        return Results.Json(await ReadAsync(guild.Id, sar), ApiJsonContext.Default.SelfRolesDto);
    }

    public static async Task<SelfRolesDto> ReadAsync(ulong guildId, SelfAssignedRolesService sar)
    {
        var saved = await sar.GetSarsAsync(guildId);
        var groups = saved
            .OrderBy(static g => g.GroupNumber)
            .Select(static g => new SelfRoleGroupDto(
                g.GroupNumber,
                g.Name,
                g.IsExclusive,
                g.RoleReq?.ToString(),
                g.Roles.OrderBy(static r => r.Id)
                    .Select(static r => new SelfRoleDto(r.RoleId.ToString(), r.LevelReq))
                    .ToArray()))
            .ToArray();

        return new(sar.GetAutoDelete(guildId), SelfAssignedRolesService.MAX_GROUPS, groups);
    }

    // Without the permission checks the owner sees a correct list, but .iam answers each member with an error.
    // A saved role skips them, so a role which became too high does not stop another change.
    public static IResult? Check(
        IHealthGuild guild,
        SetSelfRolesRequest body,
        IReadOnlySet<ulong> saved,
        bool savedAutoDelete,
        out SarGroup[] groups)
    {
        groups = [];
        if (body.Groups.Length > SelfAssignedRolesService.MAX_GROUPS)
            return ApiErrors.LimitReached;

        var parsed = new SarGroup[body.Groups.Length];
        var numbers = new HashSet<int>();
        var roleIds = new HashSet<ulong>();
        for (var i = 0; i < parsed.Length; i++)
        {
            if (body.Groups[i] is not { } g || !numbers.Add(g.Number))
                return ApiErrors.InvalidValue;

            var name = g.Name?.Trim();
            if (name is { Length: 0 or > SelfAssignedRolesService.MAX_GROUP_NAME_LENGTH })
                return ApiErrors.InvalidValue;

            ulong? requiredId = null;
            if (g.RequiredRoleId is not null)
            {
                if (!ApiLimits.TryParseId(g.RequiredRoleId, out var id))
                    return ApiErrors.InvalidValue;

                requiredId = id;
            }

            var roles = new List<Sar>(g.Roles.Length);
            foreach (var r in g.Roles)
            {
                if (r is null
                    || !ApiLimits.TryParseId(r.RoleId, out var id)
                    || !roleIds.Add(id)
                    || r.Level is < 0 or > ApiLimits.MAX_XP_LEVEL)
                    return ApiErrors.InvalidValue;

                roles.Add(new() { RoleId = id, LevelReq = r.Level });
            }

            parsed[i] = new()
            {
                GroupNumber = g.Number,
                Name = name,
                IsExclusive = g.Exclusive,
                RoleReq = requiredId,
                Roles = roles
            };
        }

        var canManageRoles = guild.BotPermissions.ManageRoles;
        var botHierarchy = guild.BotHierarchy;
        foreach (var group in parsed)
        {
            // A managed role is fine here: the bot does not give it. The booster role is the usual example.
            if (group.RoleReq is { } requiredId)
            {
                if (guild.GetRole(requiredId) is not { } required)
                    return ApiErrors.RoleNotFound;

                if (required.Everyone)
                    return ApiErrors.InvalidValue;
            }

            foreach (var sar in group.Roles)
            {
                if (guild.GetRole(sar.RoleId) is not { } role)
                    return ApiErrors.RoleNotFound;

                if (role.Everyone || role.Managed)
                    return ApiErrors.InvalidValue;

                if (!saved.Contains(sar.RoleId) && (!canManageRoles || role.Position >= botHierarchy))
                    return ApiErrors.MissingPermissions;
            }
        }

        if (body.AutoDelete && !savedAutoDelete && !guild.BotPermissions.ManageMessages)
            return ApiErrors.MissingPermissions;

        groups = parsed;
        return null;
    }
}
