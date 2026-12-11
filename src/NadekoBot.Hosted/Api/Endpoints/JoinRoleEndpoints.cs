using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NadekoBot.Db.Models;
using NadekoBot.Modules.Administration;
using NadekoBot.Modules.Administration.Services;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace NadekoBot.Hosted.Endpoints;

// The roles which the bot gives to each member who joins: .aar and .stickyroles.
public static class JoinRoleEndpoints
{
    public static RouteGroupBuilder MapJoinRoleEndpoints(this RouteGroupBuilder guild)
    {
        guild.MapGet("/join-roles", GetJoinRoles);
        guild.MapPut("/join-roles", SetJoinRoles);
        return guild;
    }

    private static async Task<IResult> GetJoinRoles(GuildRef guild, DbService db)
    {
        var (roleIds, stickyRoles) = await ReadAsync(db, guild.Id);
        return Results.Json(ToDto(roleIds, stickyRoles), ApiJsonContext.Default.JoinRolesDto);
    }

    private static async Task<IResult> SetJoinRoles(
        GuildRef guildRef,
        SetJoinRolesRequest body,
        DbService db,
        AutoAssignRoleService aar,
        StickyRolesService sticky)
    {
        var guild = guildRef.Guild;
        if (guild.CurrentUser is not { } bot)
            return ApiErrors.NotReady;

        var (saved, _) = await ReadAsync(db, guild.Id);
        if (CheckRoles(new SocketHealthGuild(guild, bot), body.RoleIds, saved, out var roleIds) is { } error)
            return error;

        await aar.SetAarRolesAsync(guild.Id, roleIds);
        await sticky.ToggleStickyRoles(guild.Id, body.StickyRoles);

        var (newRoleIds, newSticky) = await ReadAsync(db, guild.Id);
        return Results.Json(ToDto(newRoleIds, newSticky), ApiJsonContext.Default.JoinRolesDto);
    }

    // Reads without a write: GuildConfigsForId would insert a missing row.
    public static async Task<(List<ulong> RoleIds, bool StickyRoles)> ReadAsync(DbService db, ulong guildId)
    {
        await using var ctx = db.GetDbContext();
        var config = await ctx.GetTable<GuildConfig>()
                              .Where(x => x.GuildId == guildId)
                              .Select(x => new { x.AutoAssignRoleIds, x.StickyRoles })
                              .FirstOrDefaultAsyncLinqToDB();

        return (Modules.Administration.Services.GuildConfigExtensions.ParseRoleIds(config?.AutoAssignRoleIds),
            config?.StickyRoles ?? false);
    }

    // The .aar checks, else the first join gets a 403 and turns auto-assign off; a saved role skips the permission check.
    public static IResult? CheckRoles(IHealthGuild guild, IReadOnlyList<string?> input, List<ulong> saved, out ulong[] roleIds)
    {
        roleIds = [];
        if (input.Count > AutoAssignRoleService.MAX_ROLES)
            return ApiErrors.LimitReached;

        var ids = new ulong[input.Count];
        for (var i = 0; i < ids.Length; i++)
        {
            if (!ApiLimits.TryParseId(input[i], out ids[i]) || Array.IndexOf(ids, ids[i], 0, i) >= 0)
                return ApiErrors.InvalidValue;
        }

        var canManageRoles = guild.BotPermissions.ManageRoles;
        var botHierarchy = guild.BotHierarchy;
        foreach (var id in ids)
        {
            if (guild.GetRole(id) is not { } role)
                return ApiErrors.RoleNotFound;

            if (role.Everyone || role.Managed)
                return ApiErrors.InvalidValue;

            if (!saved.Contains(id) && (!canManageRoles || role.Position >= botHierarchy))
                return ApiErrors.MissingPermissions;
        }

        roleIds = ids;
        return null;
    }

    private static JoinRolesDto ToDto(List<ulong> roleIds, bool stickyRoles)
    {
        var ids = new string[roleIds.Count];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = roleIds[i].ToString();

        return new JoinRolesDto(ids, AutoAssignRoleService.MAX_ROLES, stickyRoles);
    }
}
