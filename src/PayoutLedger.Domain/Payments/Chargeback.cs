using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum ChargebackStatus { Open, Won, Lost }

public sealed class Chargeback : ExternallyIdentified
{
    private Chargeback() { } // for loading from the store

    private Chargeback(ExternalId externalId, Payment payment, decimal amount, decimal fee) : base(externalId) =>
        (PaymentId, MerchantId, Amount, Fee) = (payment.Id, payment.MerchantId, amount, fee);

    /// <summary>The <see cref="ExternallyIdentified.Id"/> of the disputed payment.</summary>
    public long PaymentId { get; private set; }

    public MerchantId MerchantId { get; private set; }
    public decimal Amount { get; private set; }
    public decimal Fee { get; private set; }
    public ChargebackStatus Status { get; private set; } = ChargebackStatus.Open;

    /// <summary>
    /// The card network pulled the money back. It is taken from the merchant's available
    /// balance at once, with the chargeback fee, even if that makes the balance negative.
    /// </summary>
    public static Chargeback Open(ExternalId externalId, Payment payment, decimal amount, FeeSchedule fees)
    {
        payment.AddDispute(amount);
        return new Chargeback(externalId, payment, amount, fees.ChargebackFee);
    }

    public bool IsSameDispute(Payment payment, decimal amount) => PaymentId == payment.Id && Amount == amount;

    /// <summary>Dr merchant available (amount + fee), Cr cash (amount), Cr fee revenue (fee).</summary>
    public EntryToPost OpenedEntry(Payment payment)
    {
        RequireOwn(payment);
        return new(EntrySource.ChargebackOpened(Id, PaymentId), $"Chargeback {ExternalId} on {payment.ExternalId}",
        [
            Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount + Fee),
            Posting.Credit(Accounts.Cash, Amount),
            Posting.Credit(Accounts.FeeRevenue, Fee),
        ]);
    }

    /// <summary>
    /// Decided for the merchant: the amount comes back (Dr cash, Cr merchant available), the fee
    /// does not. Returns null if already won (a retry).
    /// </summary>
    public EntryToPost? Win(Payment payment)
    {
        RequireOwn(payment);
        if (!MoveTo(ChargebackStatus.Won))
            return null;
        payment.RemoveDispute(Amount);
        return new(EntrySource.ChargebackWon(Id, PaymentId), $"Chargeback {ExternalId} won",
        [
            Posting.Debit(Accounts.Cash, Amount),
            Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
        ]);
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
