using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public sealed class Payment : ExternallyIdentified
{
    private Payment() { } // for loading from the store

    private Payment(ExternalId externalId, long merchantId, decimal gross, decimal fee, decimal processorFee, DateTimeOffset? settlesOn)
        : base(externalId) =>
        (MerchantId, Gross, Fee, ProcessorFee, SettlesOn) = (merchantId, gross, fee, processorFee, settlesOn);

    /// <summary>The <see cref="ExternallyIdentified.Id"/> of the merchant who sold.</summary>
    public long MerchantId { get; private set; }

    public decimal Gross { get; private set; }

    /// <summary>What the platform charges the merchant (see <see cref="FeeSchedule"/>).</summary>
    public decimal Fee { get; private set; }

    /// <summary>What the payment processor charges the platform; the processor pays out the rest.</summary>
    public decimal ProcessorFee { get; private set; }

    public decimal Net => Gross - Fee;

    /// <summary>When the processor makes the money available, so it can be settled; null if not known.</summary>
    public DateTimeOffset? SettlesOn { get; private set; }

    public bool Settled { get; private set; }

    /// <summary>Amount under open or lost chargebacks; never more than <see cref="Gross"/>.</summary>
    public decimal Disputed { get; private set; }

    public static Payment Capture(
        ExternalId externalId, Merchant merchant, decimal gross, FeeSchedule fees,
        decimal processorFee = 0, DateTimeOffset? settlesOn = null)
    {
        Money.RequirePositive(gross, "A captured amount");
        Money.RequireCents(processorFee, "The processor's fee");

        var fee = fees.ProcessingFee(gross);
        if (fee >= gross)
            throw new DomainException($"The fee {fee} would eat the whole payment.");
        if (processorFee >= gross)
            throw new DomainException($"The processor's fee {processorFee} would eat the whole payment.");

        return new Payment(externalId, merchant.Id, gross, fee, processorFee, settlesOn);
    }

    public bool IsSameCapture(Merchant merchant, decimal gross) => MerchantId == merchant.Id && Gross == gross;

    /// <summary>
    /// Dr cash (gross less the processor's fee), Dr processor fees, Cr merchant pending (net),
    /// Cr fee revenue (fee).
    /// </summary>
    public EntryToPost CapturedEntry() => new(EntrySource.Capture(Id), $"Capture {ExternalId}",
        Posting.NonZero(
            Posting.Debit(Accounts.Cash, Gross - ProcessorFee),
            Posting.Debit(Accounts.ProcessorFees, ProcessorFee),
            Posting.Credit(Accounts.MerchantPending(MerchantId), Net),
            Posting.Credit(Accounts.FeeRevenue, Fee)));

    /// <summary>True when the processor has made the money available by <paramref name="now"/>.</summary>
    public bool IsDueToSettle(DateTimeOffset now) => !Settled && SettlesOn <= now;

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
