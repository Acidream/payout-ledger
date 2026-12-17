using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum ChargebackStatus { Open, Won, Lost }

public sealed class Chargeback : ExternallyIdentified
{
    private Chargeback() { } // for loading from the store

    private Chargeback(ExternalId externalId, Payment payment, decimal amount, decimal fee, decimal processorFee) : base(externalId) =>
        (PaymentId, MerchantId, Amount, Fee, ProcessorFee) = (payment.Id, payment.MerchantId, amount, fee, processorFee);

    /// <summary>The <see cref="ExternallyIdentified.Id"/> of the disputed payment.</summary>
    public long PaymentId { get; private set; }

    /// <summary>The <see cref="ExternallyIdentified.Id"/> of the merchant who sold.</summary>
    public long MerchantId { get; private set; }

    public decimal Amount { get; private set; }

    /// <summary>What the platform charges the merchant for the dispute (see <see cref="FeeSchedule"/>).</summary>
    public decimal Fee { get; private set; }

    /// <summary>What the payment processor charged the platform for the dispute.</summary>
    public decimal ProcessorFee { get; private set; }

    /// <summary>The part of <see cref="ProcessorFee"/> the processor gave back when the dispute was won.</summary>
    public decimal ProcessorFeeReturned { get; private set; }

    public ChargebackStatus Status { get; private set; } = ChargebackStatus.Open;

    /// <summary>
    /// The card network pulled the money back. It is taken from the merchant's available
    /// balance at once, with the chargeback fee, even if that makes the balance negative.
    /// </summary>
    public static Chargeback Open(ExternalId externalId, Payment payment, decimal amount, FeeSchedule fees, decimal processorFee = 0)
    {
        Money.RequireCents(processorFee, "The processor's dispute fee");
        payment.AddDispute(amount);
        return new Chargeback(externalId, payment, amount, fees.ChargebackFee, processorFee);
    }

    public bool IsSameDispute(Payment payment, decimal amount) => PaymentId == payment.Id && Amount == amount;

    /// <summary>
    /// Dr merchant available (amount + fee), Dr processor fees (the processor's fee),
    /// Cr cash (amount + the processor's fee), Cr fee revenue (fee).
    /// </summary>
    public EntryToPost OpenedEntry(Payment payment)
    {
        RequireOwn(payment);
        return new(EntrySource.ChargebackOpened(Id, PaymentId), $"Chargeback {ExternalId} on {payment.ExternalId}",
            Posting.NonZero(
                Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount + Fee),
                Posting.Debit(Accounts.ProcessorFees, ProcessorFee),
                Posting.Credit(Accounts.Cash, Amount + ProcessorFee),
                Posting.Credit(Accounts.FeeRevenue, Fee)));
    }

    /// <summary>
    /// Decided for the merchant: the amount comes back, our fee does not. Dr cash (amount + the
    /// processor's fee it gave back), Cr merchant available (amount), Cr processor fees (what it
    /// gave back). Returns null if already won (a retry).
    /// </summary>
    public EntryToPost? Win(Payment payment, decimal processorFeeReturned = 0)
    {
        RequireOwn(payment);
        Money.RequireCents(processorFeeReturned, "The processor's returned fee");
        if (processorFeeReturned > ProcessorFee)
            throw new DomainException($"Chargeback {ExternalId} cannot get back more than its fee {ProcessorFee}.");
        if (!MoveTo(ChargebackStatus.Won))
            return null;
        ProcessorFeeReturned = processorFeeReturned;
        payment.RemoveDispute(Amount);
        return new(EntrySource.ChargebackWon(Id, PaymentId), $"Chargeback {ExternalId} won",
            Posting.NonZero(
                Posting.Debit(Accounts.Cash, Amount + ProcessorFeeReturned),
                Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
                Posting.Credit(Accounts.ProcessorFees, ProcessorFeeReturned)));
    }

    /// <summary>
    /// Decided for the cardholder. The money was already taken, so there is nothing to post.
    /// Returns false if already lost (a retry).
    /// </summary>
    public bool Lose() => MoveTo(ChargebackStatus.Lost);

    private bool MoveTo(ChargebackStatus target)
    {
        if (!StatusChange.IsDue(Status, ChargebackStatus.Open, target, $"Chargeback {ExternalId}"))
            return false;
        Status = target;
        return true;
    }

    private void RequireOwn(Payment payment)
    {
        if (payment.Id != PaymentId)
            throw new DomainException($"Chargeback {ExternalId} belongs to another payment, not {payment.ExternalId}.");
    }
}
