namespace PayoutLedger.Domain.Ledger;

/// <summary>
/// A correction a person posts by hand, once they know the cause of a difference no use case covers:
/// a processor fee not tied to a sale, money the platform took out to its own bank, a refund. It is
/// known by the id the person gives it, so entering it twice posts it once, and it is never changed:
/// a wrong one is put right by another, the other way round.
/// </summary>
public sealed class Adjustment : ExternallyIdentified
{
    public const int MaxReasonLength = 500;

    private Adjustment() => (Debit, Credit, Reason) = (null!, null!, null!); // for loading from the store

    private Adjustment(ExternalId externalId, Account debit, Account credit, decimal amount, string reason, DateTimeOffset createdAt)
        : base(externalId) =>
        (Debit, Credit, Amount, Reason, CreatedAt) = (debit, credit, amount, reason, createdAt);

    public Account Debit { get; private set; }
    public Account Credit { get; private set; }
    public decimal Amount { get; private set; }

    /// <summary>Why it was posted, for whoever reads the journal later.</summary>
    public string Reason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static Adjustment Record(
        ExternalId externalId, Account debit, Account credit, decimal amount, string reason, DateTimeOffset now)
    {
        if (debit == credit)
            throw new DomainException($"An adjustment moves money between two accounts, not from {debit} to itself.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
            throw new DomainException($"An adjustment needs a reason of 1 to {MaxReasonLength} characters.");
        return new Adjustment(externalId, debit, credit, Money.RequirePositive(amount, "An adjustment"), reason, now);
    }

    public bool IsSameAs(Adjustment other) =>
        (Debit, Credit, Amount, Reason) == (other.Debit, other.Credit, other.Amount, other.Reason);

    /// <summary>Dr the one account, Cr the other.</summary>
    public EntryToPost Entry() => new(EntrySource.Adjustment(Id), $"Adjustment {ExternalId}: {Reason}",
    [
        Posting.Debit(Debit, Amount),
        Posting.Credit(Credit, Amount),
    ]);
}
