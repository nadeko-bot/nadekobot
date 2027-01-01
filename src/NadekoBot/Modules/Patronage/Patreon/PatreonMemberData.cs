#nullable disable
namespace NadekoBot.Modules.Patronage;

public sealed record PatreonMemberData : ISubscriberData
{
    public string PatreonUserId { get; init; }
    public ulong UserId { get; init; }
    public DateTime? LastChargeDate { get; init; }
    public string LastChargeStatus { get; init; }
    public int EntitledToCents { get; init; }

    /// <summary>
    /// Number of months between charges. 12 for an annual member
    /// </summary>
    public int PledgeCadence { get; init; } = 1;

    public DateTime? NextChargeDate { get; init; }

    /// <summary>
    /// Monthly price of the highest tier the member is entitled to
    /// </summary>
    public int TierCents { get; init; }

    public DateTime? PaidThru { get; init; }

    public string UniquePlatformUserId
        => PatreonUserId;
    ulong ISubscriberData.UserId
        => UserId;
    public int Cents
        => EntitledToCents;
    public DateTime? LastCharge
        => LastChargeDate;
    public SubscriptionChargeStatus ChargeStatus
        => LastChargeStatus switch
        {
            "Paid" => SubscriptionChargeStatus.Paid,
            "Fraud" or "Refunded" or "Refunded by Patreon" => SubscriptionChargeStatus.Refunded,
            "Declined" or "Pending" => SubscriptionChargeStatus.Unpaid,
            _ => SubscriptionChargeStatus.Other,
        };

    /// <summary>
    /// Patreon reports the amount and the charge date of the whole term for members who pay for several months at once.
    /// This gives the same member as if they paid on each monthly anniversary of that charge.
    /// Members who pay monthly stay the same.
    /// </summary>
    public PatreonMemberData ToMonthly(DateTime utcNow)
    {
        if (PledgeCadence <= 1 || LastChargeDate is not { } lastChargeDate)
            return this;

        var chargedAt = lastChargeDate.ToUniversalTime();
        var paidThru = chargedAt.Date.AddMonths(PledgeCadence);

        // a paused campaign moves the renewal to a later date
        if (NextChargeDate?.ToUniversalTime().Date is { } nextCharge && nextCharge > paidThru)
            paidThru = nextCharge;

        // each date is counted from the original charge, so a charge on the 31st does not drift
        var paidAt = chargedAt;
        for (var i = 1; chargedAt.AddMonths(i) is var next && next <= utcNow && next.Date < paidThru; i++)
            paidAt = next;

        var monthlyCents = (int)Math.Round(EntitledToCents / (double)PledgeCadence);

        // the tier price keeps discounted members on the tier they bought.
        // a price above twice the paid amount is not a discount, but the yearly price of an annual-only tier
        if (TierCents > monthlyCents && TierCents <= monthlyCents * 2)
            monthlyCents = TierCents;

        return this with
        {
            EntitledToCents = monthlyCents,
            LastChargeDate = paidAt,
            PaidThru = paidThru,
        };
    }
}