namespace PayoutLedger.Domain.Ledger;

/// <summary>What happened that made the ledger post an entry. The numbers are stored: never renumber one.</summary>
public enum OperationType
{
    Capture = 1,
    Settle = 2,
    Payout = 3,
    PayoutPaid = 4,
    PayoutFailed = 5,
    ChargebackOpened = 6,
    ChargebackWon = 7,
    PayoutReturned = 8,
    Adjustment = 9,
}

/// <summary>The rows an entry can name.</summary>
[Flags]
public enum SourceRows
{
    Payment = 1,
    Payout = 2,
    Chargeback = 4,
    Adjustment = 8,
}

/// <summary>
/// The operation an entry records and the payment, payout, chargeback or adjustment it was for. Each operation
/// is posted once per row: the store refuses a second entry with the same source, so a retried
/// webhook or job cannot post twice. A chargeback names its payment too, so every entry that moved
/// a payment's money can be found by its id.
/// </summary>
public sealed record EntrySource
{
    private EntrySource(
        OperationType operationType, long? paymentId = null, long? payoutId = null, long? chargebackId = null, long? adjustmentId = null)
    {
        var named = (paymentId is null ? 0 : SourceRows.Payment)
            | (payoutId is null ? 0 : SourceRows.Payout)
            | (chargebackId is null ? 0 : SourceRows.Chargeback)
            | (adjustmentId is null ? 0 : SourceRows.Adjustment);
        if (named != RowsNamedBy(operationType))
            throw new DomainException($"A {operationType} entry names {RowsNamedBy(operationType)}, not {named}.");
        (OperationType, PaymentId, PayoutId, ChargebackId, AdjustmentId) = (operationType, paymentId, payoutId, chargebackId, adjustmentId);
    }

    /// <summary>The one place that says which rows each operation names; the others stay null.</summary>
    public static SourceRows RowsNamedBy(OperationType operation) => operation switch
    {
        OperationType.Capture or OperationType.Settle => SourceRows.Payment,
        OperationType.Payout or OperationType.PayoutPaid or OperationType.PayoutFailed or OperationType.PayoutReturned => SourceRows.Payout,
        OperationType.ChargebackOpened or OperationType.ChargebackWon => SourceRows.Payment | SourceRows.Chargeback,
        OperationType.Adjustment => SourceRows.Adjustment,
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    public OperationType OperationType { get; }
    public long? PaymentId { get; }
    public long? PayoutId { get; }
    public long? ChargebackId { get; }
    public long? AdjustmentId { get; }

    /// <summary>False while a row it names has not been added to the store (its id is still 0).</summary>
    public bool NamesStoredRows =>
        PaymentId is not <= 0 && PayoutId is not <= 0 && ChargebackId is not <= 0 && AdjustmentId is not <= 0;

    public static EntrySource Capture(long paymentId) => new(OperationType.Capture, paymentId: paymentId);
    public static EntrySource Settle(long paymentId) => new(OperationType.Settle, paymentId: paymentId);
    public static EntrySource Payout(long payoutId) => new(OperationType.Payout, payoutId: payoutId);
    public static EntrySource PayoutPaid(long payoutId) => new(OperationType.PayoutPaid, payoutId: payoutId);
    public static EntrySource PayoutFailed(long payoutId) => new(OperationType.PayoutFailed, payoutId: payoutId);
    public static EntrySource PayoutReturned(long payoutId) => new(OperationType.PayoutReturned, payoutId: payoutId);

    public static EntrySource ChargebackOpened(long chargebackId, long paymentId) =>
        new(OperationType.ChargebackOpened, paymentId: paymentId, chargebackId: chargebackId);

    public static EntrySource ChargebackWon(long chargebackId, long paymentId) =>
        new(OperationType.ChargebackWon, paymentId: paymentId, chargebackId: chargebackId);

    public static EntrySource Adjustment(long adjustmentId) => new(OperationType.Adjustment, adjustmentId: adjustmentId);

    public override string ToString() => $"{OperationType} of " + this switch
    {
        { AdjustmentId: { } a } => $"adjustment #{a}",
        { ChargebackId: { } c } => $"chargeback #{c}",
        { PayoutId: { } p } => $"payout #{p}",
        _ => $"payment #{PaymentId}",
    };
}

/// <summary>An entry the domain wants posted: what it is for, a description, and its postings.</summary>
public sealed record EntryToPost(EntrySource Source, string Description, IReadOnlyList<Posting> Postings);
