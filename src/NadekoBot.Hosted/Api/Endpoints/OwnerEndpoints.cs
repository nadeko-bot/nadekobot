using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace NadekoBot.Hosted.Endpoints;

public static class OwnerEndpoints
{
    public static RouteGroupBuilder MapOwnersEndpoints(this RouteGroupBuilder owner)
    {
        owner.MapGet("/owners", GetOwners);
        owner.MapPut("/owners", SetOwners);
        return owner;
    }

    private static async Task<IResult> GetOwners(IBotCredsProvider credsProvider, DiscordSocketClient client, DbService db)
        => Results.Json(await ReadOwnersInternalAsync(credsProvider, client, db), ApiJsonContext.Default.OwnersDto);

    // The reload refills the owner list which every owner check reads, so the next command uses it.
    private static async Task<IResult> SetOwners(
        SetOwnersRequest body,
        CredsStore creds,
        IBotCredsProvider credsProvider,
        DiscordSocketClient client,
        DbService db)
    {
        if (!OwnerIdList.TryParse(body.Ids, out var owners))
            return ApiErrors.InvalidValue;

        await creds.SetOwnersAsync(owners);
        credsProvider.Reload();
        Log.Information("The bot owners were replaced over the API");
        return Results.Json(await ReadOwnersInternalAsync(credsProvider, client, db), ApiJsonContext.Default.OwnersDto);
    }

    private static async Task<OwnersDto> ReadOwnersInternalAsync(
        IBotCredsProvider credsProvider,
        DiscordSocketClient client,
        DbService db)
    {
        var ownerIds = credsProvider.GetCreds().OwnerIds;
        var ids = new ulong[ownerIds.Count];
        ownerIds.CopyTo(ids, 0);

        var names = new string?[ids.Length];
        var avatars = new string?[ids.Length];
        var uncached = new List<ulong>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            if (client.GetUser(ids[i]) is { Username: not null } user)
            {
                names[i] = user.Username;
                avatars[i] = StoredUsers.UserAvatarUrl(user);
            }
            else
                uncached.Add(ids[i]);
        }

        var stored = await StoredUsers.ReadAsync(db, uncached);
        var owners = new OwnerDto[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var known = stored.GetValueOrDefault(ids[i]);
            owners[i] = new(ids[i].ToString(), names[i] ?? known.Username, avatars[i] ?? known.AvatarUrl);
        }

        return new(owners);
    }
}
