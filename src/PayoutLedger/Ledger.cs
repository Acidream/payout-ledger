namespace PayoutLedger;

/// <summary>A signed amount on one account: positive is a debit, negative is a credit.</summary>
public sealed record Posting(Account Account, decimal Amount)
{
    public static Posting Debit(Account account, decimal amount) => new(account, amount);
    public static Posting Credit(Account account, decimal amount) => new(account, -amount);
}

public sealed record JournalEntry(
    long Sequence,
    string IdempotencyKey,
    string Description,
    DateTimeOffset PostedAt,
    IReadOnlyList<Posting> Postings);

public sealed class LedgerException(string message) : Exception(message);

/// <summary>
/// An append-only, double-entry ledger in one currency. Every entry must sum to zero,
/// entries are never changed (mistakes are fixed with new entries), and every entry
/// carries an idempotency key so a retried webhook or job cannot post twice.
/// Not thread-safe: <see cref="PaymentsBook"/> is its only writer and holds the lock.
/// </summary>
public sealed class Ledger(TimeProvider clock)
{
    private readonly List<JournalEntry> _entries = [];
    private readonly Dictionary<string, JournalEntry> _entriesByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<Account, decimal> _balances = [];

    public Ledger() : this(TimeProvider.System) { }

    public IReadOnlyList<JournalEntry> Entries => _entries;

    /// <summary>
    /// Posts an entry whose amounts sum to zero. Posting again with the same key and the same
    /// postings returns the first entry unchanged; the same key with other postings is an error.
    /// </summary>
    public JournalEntry Post(string idempotencyKey, string description, params Posting[] postings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        if (postings.Length < 2)
            throw new LedgerException("An entry needs at least two postings.");
        if (postings.Any(p => p.Amount == 0))
            throw new LedgerException("A posting cannot be zero.");
        var total = postings.Sum(p => p.Amount);
        if (total != 0)
            throw new LedgerException($"Entry does not balance: postings sum to {total}.");

        if (_entriesByKey.TryGetValue(idempotencyKey, out var existing))
        {
            if (!existing.Postings.SequenceEqual(postings))
                throw new LedgerException(
                    $"Idempotency key '{idempotencyKey}' was already used for different postings.");
            return existing;
        }

        var entry = new JournalEntry(
            _entries.Count + 1, idempotencyKey, description, clock.GetUtcNow(), postings.ToArray());
        foreach (var posting in postings)
            _balances[posting.Account] = _balances.GetValueOrDefault(posting.Account) + posting.Amount;

        _entries.Add(entry);
        _entriesByKey.Add(idempotencyKey, entry);
        return entry;
    }

    /// <summary>Debits minus credits.</summary>
    public decimal Balance(Account account) => _balances.GetValueOrDefault(account);

    public IReadOnlyList<(Account Account, decimal Balance)> Balances() =>
        _balances
            .Select(b => (Account: b.Key, Balance: b.Value))
            .OrderBy(b => b.Account.Code, StringComparer.Ordinal)
            .ToArray();

    /// <summary>All balances sum to zero. Always true if every entry balanced; a cheap sanity check.</summary>
    public bool IsInBalance() => _balances.Values.Sum() == 0;
}
