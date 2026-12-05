using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace NadekoBot.Db.Models;

/// <summary>
/// The personal time zone of a member. Reminders with a clock time or a date use it.
/// </summary>
public sealed class UserTimezone
{
    public const int MAX_ID_LENGTH = 64;

    /// <summary>
    /// Discord id of the member. Primary key.
    /// </summary>
    public ulong UserId { get; set; }

    /// <summary>
    /// IANA or Windows id of the time zone, as <see cref="TimeZoneInfo.Id" /> gives it.
    /// </summary>
    public string TimeZoneId { get; set; } = null!;
}

public sealed class UserTimezoneConfiguration : IEntityTypeConfiguration<UserTimezone>
{
    public void Configure(EntityTypeBuilder<UserTimezone> builder)
    {
        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).ValueGeneratedNever();
        builder.Property(x => x.TimeZoneId).HasMaxLength(UserTimezone.MAX_ID_LENGTH).IsRequired();
    }
}
