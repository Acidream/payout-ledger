namespace PayoutLedger.Domain.Ledger;

/// <summary>
/// One balanced, immutable ledger entry. Its idempotency key (e.g. <c>capture:pay_1</c>) is unique,
/// so a retried webhook or job cannot post twice.
/// </summary>
public sealed class JournalEntry
{
    private readonly List<Posting> _postings = [];

    private JournalEntry() => IdempotencyKey = Description = null!; // for EF Core

    private JournalEntry(string idempotencyKey, string description, DateTimeOffset postedAt) =>
        (IdempotencyKey, Description, PostedAt) = (idempotencyKey, description, postedAt);

    /// <summary>Assigned by the database, in posting order.</summary>
    public long Sequence { get; private set; }

    public string IdempotencyKey { get; private set; }
    public string Description { get; private set; }
    public DateTimeOffset PostedAt { get; private set; }
    public IReadOnlyList<Posting> Postings => _postings;

    public static JournalEntry Create(
        string idempotencyKey, string description, DateTimeOffset postedAt, IReadOnlyList<Posting> postings)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new DomainException("An entry needs an idempotency key.");
        if (postings.Count < 2)
            throw new DomainException("An entry needs at least two postings.");
        if (postings.Any(p => p.Amount == 0))
            throw new DomainException("A posting cannot be zero.");
        var total = postings.Sum(p => p.Amount);
        if (total != 0)
            throw new DomainException($"Entry does not balance: postings sum to {total}.");

        var entry = new JournalEntry(idempotencyKey, description, postedAt);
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
