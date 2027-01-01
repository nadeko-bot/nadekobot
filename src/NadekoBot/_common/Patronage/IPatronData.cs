namespace NadekoBot.Modules.Patronage;

public interface ISubscriberData
{
    public string UniquePlatformUserId { get; }
    public ulong UserId { get; }
    public int Cents { get; }
    
    public DateTime? LastCharge { get; }
    public SubscriptionChargeStatus ChargeStatus { get; }

    /// <summary>
    /// Last day of a term of several months which is paid at once. Null for monthly subscribers.
    /// For such a term, <see cref="LastCharge"/> is the latest monthly anniversary of the charge,
    /// and 0 <see cref="Cents"/> means that the platform ended the term early.
    /// </summary>
    public DateTime? PaidThru { get; }
}