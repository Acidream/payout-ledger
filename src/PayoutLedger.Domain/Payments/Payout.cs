using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum PayoutStatus { InTransit, Paid, Failed }

public sealed class Payout
{
    private Payout() => ExternalId = MerchantId = null!; // for EF Core

    private Payout(string externalId, string merchantId, decimal amount) =>
        (ExternalId, MerchantId, Amount) = (externalId, merchantId, amount);

    /// <summary>The database's own id, assigned when this is added to the store; 0 until then.</summary>
    public long Id { get; private set; }

    /// <summary>The id it has outside this system; see <see cref="Domain.ExternalId"/>.</summary>
    public string ExternalId { get; private set; }
    public string MerchantId { get; private set; }
    public decimal Amount { get; private set; }
    public PayoutStatus Status { get; private set; } = PayoutStatus.InTransit;

    /// <summary>
    /// Pays out the whole available balance, or returns null when it is below the minimum,
    /// including when chargebacks made it negative: that debt is carried forward and later
    /// sales pay it back before the merchant is paid again.
    /// </summary>
    public static Payout? Create(string externalId, string merchantId, decimal available, FeeSchedule fees)
    {
        Domain.ExternalId.Require(externalId, "payout");
        return available < fees.MinimumPayout ? null : new Payout(externalId, merchantId, available);
    }

    /// <summary>Dr merchant available, Cr payouts in transit.</summary>
    public Posting[] CreatedPostings() =>
    [
        Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount),
        Posting.Credit(Accounts.PayoutsInTransit, Amount),
    ];

    /// <summary>The bank confirmed the transfer. Returns false if already paid (a retry).</summary>
    public bool MarkPaid()
    {
        if (Status == PayoutStatus.Paid)
            return false;
        if (Status != PayoutStatus.InTransit)
            throw new DomainException($"Payout {ExternalId} is {Status} and cannot become Paid.");
        Status = PayoutStatus.Paid;
        return true;
    }

    /// <summary>Dr payouts in transit, Cr cash.</summary>
    public Posting[] PaidPostings() =>
    [
        Posting.Debit(Accounts.PayoutsInTransit, Amount),
        Posting.Credit(Accounts.Cash, Amount),
    ];

    /// <summary>The bank returned the transfer. Returns false if already failed (a retry).</summary>
    public bool MarkFailed()
    {
        if (Status == PayoutStatus.Failed)
            return false;
        if (Status != PayoutStatus.InTransit)
            throw new DomainException($"Payout {ExternalId} is {Status} and cannot become Failed.");
        Status = PayoutStatus.Failed;
        return true;
    }

    /// <summary>Dr payouts in transit, Cr merchant available: the money goes back.</summary>
    public Posting[] FailedPostings() =>
    [
        Posting.Debit(Accounts.PayoutsInTransit, Amount),
        Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
    ];
}
