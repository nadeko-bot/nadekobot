using DryIoc;
using LinqToDB.Extensions;
using Microsoft.Extensions.DependencyInjection;
using NadekoBot.Common.ModuleBehaviors;
using NadekoBot.Modules.Utility.AiAgent;

namespace NadekoBot.Common.Fluxer;

/// <summary>What the bot on Fluxer has in another form than the bot on Discord.</summary>
/// <param name="main">The Discord side of the same program. Both sides use its database, cache and messages.</param>
public sealed class FluxerSide(FluxerInstance instance, AccountLinks links, DbService db, Bot? main)
{
    public FluxerInstance Instance { get; } = instance;
    public AccountLinks Links { get; } = links;
    public DbService Db { get; } = db;
    public Bot? Main { get; } = main;

    /// <summary>Returns the settings of a client as they are for Discord, or changes them for Fluxer.</summary>
    public static DiscordSocketConfig Configure(FluxerSide? side, DiscordSocketConfig config)
    {
        if (side is null)
            return config;

        // Fluxer acts as one more shard, so each job for the whole bot runs on shard 0 only. The translator hides it from Fluxer.
        config.TotalShards = config.ShardId + 1;
        FluxerClient.Apply(config, side.Instance, side.Links);
        return config;
    }

    public void AddTo(IContainer svcs, DiscordSocketClient client)
    {
        TurnOffInternal(svcs);

        svcs.RegisterInstance(Links, IfAlreadyRegistered.Replace);
        if (Main is null)
        {
            svcs.RegisterInstance(PlatformClients.OnlyFluxer(client), IfAlreadyRegistered.Replace);
            return;
        }

        var clients = Main.Services.GetRequiredService<PlatformClients>();
        clients.AddFluxer(client);
        svcs.RegisterInstance(clients, IfAlreadyRegistered.Replace);
        svcs.RegisterInstance(Main.Services.GetRequiredService<IBotCache>(), IfAlreadyRegistered.Replace);
        svcs.RegisterInstance<IPubSub>(new FluxerPubSub(Main.Services.GetRequiredService<IPubSub>()), IfAlreadyRegistered.Replace);
    }

    // Modules need the services, but without these types nothing starts a service and it sees no message.
    private static void TurnOffInternal(IContainer svcs)
    {
        foreach (var reg in svcs.GetServiceRegistrations().ToArray())
        {
            var type = reg.ImplementationType;
            if (type is null || reg.ServiceType == type || !IsDiscordOnlyInternal(type))
                continue;

            if (reg.ServiceType.IsAssignableTo(typeof(IBehavior)) || type.IsAssignableTo(typeof(IAiTool)))
                svcs.Unregister(reg.ServiceType, reg.OptionalServiceKey, FactoryType.Service, x => x.FactoryID == reg.Factory.FactoryID);
        }
    }

    // The generated class of an AI tool has no attributes. It takes the adapter, which has them.
    private static bool IsDiscordOnlyInternal(Type type)
        => type.HasAttribute<DiscordOnlyAttribute>()
           || (type.IsAssignableTo(typeof(IAiTool))
               && type.GetConstructors()
                   .SelectMany(static x => x.GetParameters())
                   .Any(static x => x.ParameterType.HasAttribute<DiscordOnlyAttribute>()));
}
