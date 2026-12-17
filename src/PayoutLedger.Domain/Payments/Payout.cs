using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum PayoutStatus { InTransit, Paid, Failed }

public sealed class Payout : ExternallyIdentified
{
    private Payout() { } // for loading from the store

    private Payout(ExternalId externalId, MerchantId merchantId, decimal amount) : base(externalId) =>
        (MerchantId, Amount) = (merchantId, amount);

    public MerchantId MerchantId { get; private set; }
    public decimal Amount { get; private set; }
    public PayoutStatus Status { get; private set; } = PayoutStatus.InTransit;

    /// <summary>
    /// Pays out the whole available balance, or returns null when it is below the minimum,
    /// including when chargebacks made it zero or negative: that debt is carried forward and later
    /// sales pay it back before the merchant is paid again.
    /// </summary>
    /// <param name="available">The merchant's available balance, locked so no other unit pays it out too.</param>
    public static Payout? Create(ExternalId externalId, MerchantId merchantId, AccountBalance available, FeeSchedule fees)
    {
        if (available.Account != Accounts.MerchantAvailable(merchantId))
            throw new DomainException($"A payout to {merchantId} is paid from their available balance, not {available.Account}.");
        var owed = Accounts.OwedToMerchant(available.Balance);
        return owed < fees.MinimumPayout ? null : new Payout(externalId, merchantId, owed);
    }

    public bool IsFor(MerchantId merchantId) => MerchantId == merchantId;

    /// <summary>Dr merchant available, Cr payouts in transit.</summary>
    public EntryToPost CreatedEntry() => new(EntrySource.Payout(Id), $"Payout {ExternalId} to {MerchantId}",
    [
        Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount),
        Posting.Credit(Accounts.PayoutsInTransit, Amount),
    ]);

    /// <summary>
    /// The bank confirmed the transfer: Dr payouts in transit, Cr cash.
    /// Returns null if already paid (a retry).
    /// </summary>
    public EntryToPost? MarkPaid() => MoveTo(PayoutStatus.Paid) ? new(EntrySource.PayoutPaid(Id), $"Payout {ExternalId} paid",
    [
        Posting.Debit(Accounts.PayoutsInTransit, Amount),
        Posting.Credit(Accounts.Cash, Amount),
    ]) : null;

    /// <summary>
    /// The bank returned the transfer: Dr payouts in transit, Cr merchant available, so the money
    /// goes back. Returns null if already failed (a retry).
    /// </summary>
    public EntryToPost? MarkFailed() => MoveTo(PayoutStatus.Failed) ? new(EntrySource.PayoutFailed(Id), $"Payout {ExternalId} failed, funds returned",
    [
        Posting.Debit(Accounts.PayoutsInTransit, Amount),
        Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
    ]) : null;

    private bool MoveTo(PayoutStatus target)
    {
        if (!StatusChange.IsDue(Status, PayoutStatus.InTransit, target, $"Payout {ExternalId}"))
            return false;
        Status = target;
        return true;
    }
}
