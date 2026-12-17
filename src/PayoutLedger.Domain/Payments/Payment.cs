using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public sealed class Payment
{
    private Payment() => ExternalId = MerchantId = null!; // for EF Core

    private Payment(string externalId, string merchantId, decimal gross, decimal fee) =>
        (ExternalId, MerchantId, Gross, Fee) = (externalId, merchantId, gross, fee);

    /// <summary>The database's own id, assigned when this is added to the store; 0 until then.</summary>
    public long Id { get; private set; }

    /// <summary>The id it has outside this system; see <see cref="Domain.ExternalId"/>.</summary>
    public string ExternalId { get; private set; }
    public string MerchantId { get; private set; }
    public decimal Gross { get; private set; }
    public decimal Fee { get; private set; }
    public decimal Net => Gross - Fee;
    public bool Settled { get; private set; }

    /// <summary>Amount under open or lost chargebacks; never more than <see cref="Gross"/>.</summary>
    public decimal Disputed { get; private set; }

    public static Payment Capture(string externalId, string merchantId, decimal gross, FeeSchedule fees)
    {
        Domain.ExternalId.Require(externalId, "payment");
        if (gross <= 0)
            throw new DomainException("A captured amount must be positive.");

        var fee = fees.ProcessingFee(gross);
        if (fee >= gross)
            throw new DomainException($"The fee {fee} would eat the whole payment.");

        return new Payment(externalId, merchantId, gross, fee);
    }

    public bool IsSameCapture(string merchantId, decimal gross) => MerchantId == merchantId && Gross == gross;

    /// <summary>Dr cash (gross), Cr merchant pending (net), Cr fee revenue (fee).</summary>
    public Posting[] CapturePostings() =>
    [
        Posting.Debit(Accounts.Cash, Gross),
        Posting.Credit(Accounts.MerchantPending(MerchantId), Net),
        Posting.Credit(Accounts.FeeRevenue, Fee),
    ];

    /// <summary>Returns false if it was already settled (a retry).</summary>
    public bool Settle()
    {
        if (Settled)
            return false;
        Settled = true;
        return true;
    }

    /// <summary>Dr merchant pending, Cr merchant available.</summary>
    public Posting[] SettlePostings() =>
    [
        Posting.Debit(Accounts.MerchantPending(MerchantId), Net),
        Posting.Credit(Accounts.MerchantAvailable(MerchantId), Net),
    ];

    internal void AddDispute(decimal amount)
    {
        if (amount <= 0)
            throw new DomainException("A chargeback amount must be positive.");
        if (Disputed + amount > Gross)
            throw new DomainException($"Chargebacks on {ExternalId} would exceed its amount {Gross}.");
        Disputed += amount;
    }

    internal void RemoveDispute(decimal amount) => Disputed -= amount;
}
