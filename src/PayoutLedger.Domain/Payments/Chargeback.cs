using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum ChargebackStatus { Open, Won, Lost }

public sealed class Chargeback
{
    private Chargeback() => ExternalId = MerchantId = null!; // for EF Core

    private Chargeback(string externalId, Payment payment, decimal amount, decimal fee) =>
        (ExternalId, PaymentId, MerchantId, Amount, Fee) = (externalId, payment.Id, payment.MerchantId, amount, fee);

    /// <summary>The database's own id, assigned when this is added to the store; 0 until then.</summary>
    public long Id { get; private set; }

    /// <summary>The id it has outside this system; see <see cref="Domain.ExternalId"/>.</summary>
    public string ExternalId { get; private set; }

    /// <summary>The database id of the disputed payment.</summary>
    public long PaymentId { get; private set; }

    public string MerchantId { get; private set; }
    public decimal Amount { get; private set; }
    public decimal Fee { get; private set; }
    public ChargebackStatus Status { get; private set; } = ChargebackStatus.Open;

    /// <summary>
    /// The card network pulled the money back. It is taken from the merchant's available
    /// balance at once, with the chargeback fee, even if that makes the balance negative.
    /// </summary>
    public static Chargeback Open(string externalId, Payment payment, decimal amount, FeeSchedule fees)
    {
        Domain.ExternalId.Require(externalId, "chargeback");
        payment.AddDispute(amount);
        return new Chargeback(externalId, payment, amount, fees.ChargebackFee);
    }

    /// <summary>Dr merchant available (amount + fee), Cr cash (amount), Cr fee revenue (fee).</summary>
    public Posting[] OpenedPostings() =>
    [
        Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount + Fee),
        Posting.Credit(Accounts.Cash, Amount),
        Posting.Credit(Accounts.FeeRevenue, Fee),
    ];

    /// <summary>
    /// Decided for the merchant: the amount comes back, the fee does not.
    /// Returns false if already won (a retry).
    /// </summary>
    public bool Win(Payment payment)
    {
        if (payment.Id != PaymentId)
            throw new DomainException($"Chargeback {ExternalId} belongs to another payment, not {payment.ExternalId}.");
        if (Status == ChargebackStatus.Won)
            return false;
        if (Status != ChargebackStatus.Open)
            throw new DomainException($"Chargeback {ExternalId} is {Status} and cannot become Won.");
        Status = ChargebackStatus.Won;
        payment.RemoveDispute(Amount);
        return true;
    }

    /// <summary>Dr cash, Cr merchant available.</summary>
    public Posting[] WonPostings() =>
    [
        Posting.Debit(Accounts.Cash, Amount),
        Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
    ];

    /// <summary>
    /// Decided for the cardholder. The money was already taken, so there is nothing to post.
    /// Returns false if already lost (a retry).
    /// </summary>
    public bool Lose()
    {
        if (Status == ChargebackStatus.Lost)
            return false;
        if (Status != ChargebackStatus.Open)
            throw new DomainException($"Chargeback {ExternalId} is {Status} and cannot become Lost.");
        Status = ChargebackStatus.Lost;
        return true;
    }
}
