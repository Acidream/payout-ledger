namespace PayoutLedger.Domain.Ledger;

/// <summary>A signed amount on one account: positive is a debit, negative is a credit.</summary>
public sealed class Posting
{
    private Posting() => Account = null!; // for loading from the store

    private Posting(Account account, decimal amount) => (Account, Amount) = (account, amount);

    /// <summary>Position in its entry, 1-based; keeps the order the entry was written in.</summary>
    public int Line { get; internal set; }

    public Account Account { get; private set; }
    public decimal Amount { get; private set; }

    public static Posting Debit(Account account, decimal amount) => new(account, amount);
    public static Posting Credit(Account account, decimal amount) => new(account, -amount);

    /// <summary>The postings that move money, leaving out zero ones (e.g. a fee that was not charged).</summary>
    public static Posting[] NonZero(params Posting[] postings) => postings.Where(p => p.Amount != 0).ToArray();
}
