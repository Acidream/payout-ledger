namespace PayoutLedger.Domain.Ledger;

/// <summary>
/// What happened that made the ledger post an entry. The numbers are the ids of the OperationTypes
/// table: never renumber one.
/// </summary>
public enum OperationType
{
    Capture = 1,
    Settle = 2,
    Payout = 3,
    PayoutPaid = 4,
    PayoutFailed = 5,
    ChargebackOpened = 6,
    ChargebackWon = 7,
}

/// <summary>
/// The operation an entry records and the payment, payout or chargeback it was for. Each operation
/// is posted once per row: the database refuses a second entry with the same source, so a retried
/// webhook or job cannot post twice. A chargeback names its payment too, so every entry that moved
/// a payment's money can be found by its id.
/// </summary>
public sealed record EntrySource
{
    private EntrySource(OperationType operationType, long? paymentId = null, long? payoutId = null, long? chargebackId = null)
    {
        if (paymentId <= 0 || payoutId <= 0 || chargebackId <= 0)
            throw new DomainException($"A {operationType} entry can only name a row that has been added to the store.");
        (OperationType, PaymentId, PayoutId, ChargebackId) = (operationType, paymentId, payoutId, chargebackId);
    }

    public OperationType OperationType { get; }
    public long? PaymentId { get; }
    public long? PayoutId { get; }
    public long? ChargebackId { get; }

    public static EntrySource Capture(long paymentId) => new(OperationType.Capture, paymentId: paymentId);
    public static EntrySource Settle(long paymentId) => new(OperationType.Settle, paymentId: paymentId);
    public static EntrySource Payout(long payoutId) => new(OperationType.Payout, payoutId: payoutId);
    public static EntrySource PayoutPaid(long payoutId) => new(OperationType.PayoutPaid, payoutId: payoutId);
    public static EntrySource PayoutFailed(long payoutId) => new(OperationType.PayoutFailed, payoutId: payoutId);

    public static EntrySource ChargebackOpened(long chargebackId, long paymentId) =>
        new(OperationType.ChargebackOpened, paymentId: paymentId, chargebackId: chargebackId);

    public static EntrySource ChargebackWon(long chargebackId, long paymentId) =>
        new(OperationType.ChargebackWon, paymentId: paymentId, chargebackId: chargebackId);

    public override string ToString() =>
        $"{OperationType} of " + (ChargebackId is { } c ? $"chargeback #{c}" : PayoutId is { } p ? $"payout #{p}" : $"payment #{PaymentId}");
}
