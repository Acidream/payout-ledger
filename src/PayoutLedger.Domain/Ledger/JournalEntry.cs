namespace PayoutLedger.Domain.Ledger;

/// <summary>
/// One balanced, immutable ledger entry. It names the operation it records and the payment, payout,
/// chargeback or adjustment it was for (see <see cref="EntrySource"/>); the store allows one entry per
/// operation and row, so a retried webhook or job cannot post twice.
/// </summary>
public sealed class JournalEntry
{
    private readonly List<Posting> _postings = [];

    private JournalEntry() => Description = null!; // for loading from the store

    private JournalEntry(EntrySource source, string description, DateTimeOffset postedAt) =>
        (OperationType, PaymentId, PayoutId, ChargebackId, AdjustmentId, Description, PostedAt) =
            (source.OperationType, source.PaymentId, source.PayoutId, source.ChargebackId, source.AdjustmentId,
                description, postedAt);

    /// <summary>Assigned by the store, in posting order.</summary>
    public long Sequence { get; private set; }

    public OperationType OperationType { get; private set; }

    /// <summary>Set on capture, settle and chargeback entries.</summary>
    public long? PaymentId { get; private set; }

    /// <summary>Set on payout entries.</summary>
    public long? PayoutId { get; private set; }

    /// <summary>Set on chargeback entries.</summary>
    public long? ChargebackId { get; private set; }

    /// <summary>Set on adjustment entries.</summary>
    public long? AdjustmentId { get; private set; }

    public string Description { get; private set; }
    public DateTimeOffset PostedAt { get; private set; }
    public IReadOnlyList<Posting> Postings => _postings;

    public static JournalEntry Create(EntryToPost toPost, DateTimeOffset postedAt)
    {
        var (source, description, postings) = toPost;
        if (!source.NamesStoredRows)
            throw new DomainException($"{source} names a row that has not been added to the store.");
        if (postings.Count < 2)
            throw new DomainException("An entry needs at least two postings.");
        if (postings.Any(p => p.Amount == 0))
            throw new DomainException("A posting cannot be zero.");
        var total = postings.Sum(p => p.Amount);
        if (total != 0)
            throw new DomainException($"Entry does not balance: postings sum to {total}.");

        var entry = new JournalEntry(source, description, postedAt);
        for (var i = 0; i < postings.Count; i++)
        {
            postings[i].Line = i + 1;
            entry._postings.Add(postings[i]);
        }
        return entry;
    }

    /// <summary>True when <paramref name="other"/> moves the same amounts on the same accounts.</summary>
    public bool HasSamePostings(IReadOnlyList<Posting> other) =>
        Normalize(_postings).SequenceEqual(Normalize(other));

    private static IEnumerable<(string, decimal)> Normalize(IEnumerable<Posting> postings) =>
        postings.Select(p => (p.Account.Code, p.Amount)).Order();
}
