using LinqToDB;
using LinqToDB.EntityFrameworkCore;
using NadekoBot.Db.Models;

namespace NadekoBot.Common.Fluxer;

/// <summary>
/// Each Fluxer server gives out its own ids. With another server, the data and the links in the database
/// would belong to other people.
/// </summary>
public static class FluxerServers
{
    /// <summary>Returns the address in the database when it is another server, or null when the bot may start.</summary>
    public static async Task<string?> FindConflictAsync(DbService db, string address, ulong applicationId)
    {
        await using var ctx = db.GetDbContext();
        var servers = ctx.GetTable<FluxerServer>();
        var known = await servers.FirstOrDefaultAsyncLinqToDB(x => x.Id == FluxerServer.ONLY_ID);
        if (known is null)
        {
            await servers.InsertAsync(() => new FluxerServer
            {
                Id = FluxerServer.ONLY_ID,
                Address = address,
                ApplicationId = applicationId
            });
            return null;
        }

        var isSameAddress = string.Equals(known.Address, address, StringComparison.OrdinalIgnoreCase);

        // The same application at a new address is a server which moved.
        if (!isSameAddress && known.ApplicationId != applicationId)
            return known.Address;

        if (!isSameAddress || known.ApplicationId != applicationId)
        {
            await servers
                .Where(x => x.Id == FluxerServer.ONLY_ID)
                .Set(static x => x.Address, address)
                .Set(static x => x.ApplicationId, applicationId)
                .UpdateAsync();
        }

        return null;
    }
}
