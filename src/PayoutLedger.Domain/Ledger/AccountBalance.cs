namespace PayoutLedger.Domain.Ledger;

/// <summary>
/// Running balance of one account (debits minus credits), kept next to the journal so a balance
/// is one row to read instead of a sum over every posting.
/// </summary>
public sealed class AccountBalance
{
    private AccountBalance() => Account = null!; // for loading from the store

    public AccountBalance(Account account) => Account = account;

    public Account Account { get; private set; }
    public decimal Balance { get; private set; }

    public void Apply(Posting posting)
    {
        if (posting.Account != Account)
            throw new DomainException($"Posting for {posting.Account} applied to {Account}.");
        Balance += posting.Amount;
    }
}
