using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public sealed class Payment : ExternallyIdentified
{
    private Payment() { } // for loading from the store

    private Payment(ExternalId externalId, MerchantId merchantId, decimal gross, decimal fee) : base(externalId) =>
        (MerchantId, Gross, Fee) = (merchantId, gross, fee);

    public MerchantId MerchantId { get; private set; }
    public decimal Gross { get; private set; }
    public decimal Fee { get; private set; }
    public decimal Net => Gross - Fee;
    public bool Settled { get; private set; }

    /// <summary>Amount under open or lost chargebacks; never more than <see cref="Gross"/>.</summary>
    public decimal Disputed { get; private set; }

    public static Payment Capture(ExternalId externalId, MerchantId merchantId, decimal gross, FeeSchedule fees)
    {
        Money.RequirePositive(gross, "A captured amount");

        var fee = fees.ProcessingFee(gross);
        if (fee >= gross)
            throw new DomainException($"The fee {fee} would eat the whole payment.");

        return new Payment(externalId, merchantId, gross, fee);
    }

    public bool IsSameCapture(MerchantId merchantId, decimal gross) => MerchantId == merchantId && Gross == gross;

    /// <summary>Dr cash (gross), Cr merchant pending (net), Cr fee revenue (fee).</summary>
    public EntryToPost CapturedEntry() => new(EntrySource.Capture(Id), $"Capture {ExternalId} for {MerchantId}",
    [
        Posting.Debit(Accounts.Cash, Gross),
        Posting.Credit(Accounts.MerchantPending(MerchantId), Net),
        Posting.Credit(Accounts.FeeRevenue, Fee),
    ]);

    /// <summary>
    /// Dr merchant pending, Cr merchant available: the net becomes payable.
    /// Returns null if it was already settled (a retry).
    /// </summary>
    public EntryToPost? Settle()
    {
        if (Settled)
            return null;
        Settled = true;
        return new(EntrySource.Settle(Id), $"Settle {ExternalId}",
        [
            Posting.Debit(Accounts.MerchantPending(MerchantId), Net),
            Posting.Credit(Accounts.MerchantAvailable(MerchantId), Net),
        ]);
    }

    internal void AddDispute(decimal amount)
    {
        Money.RequirePositive(amount, "A chargeback amount");
        if (Disputed + amount > Gross)
            throw new DomainException($"Chargebacks on {ExternalId} would exceed its amount {Gross}.");
        Disputed += amount;
    }

    internal void RemoveDispute(decimal amount) => Disputed -= amount;
}
