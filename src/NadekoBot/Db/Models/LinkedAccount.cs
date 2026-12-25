using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace NadekoBot.Db.Models;

/// <summary>
/// A member who has an account on both platforms. Each account can be in one link only.
/// </summary>
public sealed class LinkedAccount
{
    /// <summary>
    /// Fluxer id of the member, with the prefix. Primary key.
    /// </summary>
    public ulong FluxerUserId { get; set; }

    /// <summary>
    /// Discord id of the member. The bot uses it on both platforms.
    /// </summary>
    public ulong DiscordUserId { get; set; }

    public DateTime DateAdded { get; set; }

    /// <summary>
    /// False until the bot also moved the data which it wrote for the Fluxer id while it made the link.
    /// </summary>
    public bool IsSettled { get; set; }
}

public sealed class LinkedAccountConfiguration : IEntityTypeConfiguration<LinkedAccount>
{
    public void Configure(EntityTypeBuilder<LinkedAccount> builder)
    {
        builder.HasKey(x => x.FluxerUserId);
        builder.Property(x => x.FluxerUserId).ValueGeneratedNever();
        builder.HasIndex(x => x.DiscordUserId).IsUnique();
    }
}

/// <summary>
/// The Fluxer server which the ids in this database belong to. The table has one row.
/// </summary>
public sealed class FluxerServer
{
    public const int ONLY_ID = 1;

    public int Id { get; set; }

    public string Address { get; set; } = null!;

    /// <summary>
    /// The id of the bot's application. It stays the same when the server gets a new address.
    /// </summary>
    public ulong ApplicationId { get; set; }
}

public sealed class FluxerServerConfiguration : IEntityTypeConfiguration<FluxerServer>
{
    public void Configure(EntityTypeBuilder<FluxerServer> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Address).IsRequired();
    }
}
