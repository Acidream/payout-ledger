namespace PayoutLedger.Tests;

public class LedgerTests
{
    [Fact]
    public void Rejects_an_entry_that_does_not_balance()
    {
        var ledger = new Ledger();

        var error = Assert.Throws<LedgerException>(() => ledger.Post("k1", "bad",
            Posting.Debit(Accounts.Cash, 10m),
            Posting.Credit(Accounts.FeeRevenue, 9m)));

        Assert.Contains("does not balance", error.Message);
        Assert.Empty(ledger.Entries);
    }

    [Fact]
    public void Rejects_zero_postings()
    {
        var ledger = new Ledger();

        Assert.Throws<LedgerException>(() => ledger.Post("k1", "zero",
            Posting.Debit(Accounts.Cash, 0m),
            Posting.Credit(Accounts.FeeRevenue, 0m)));
    }

    [Fact]
    public void Debits_are_positive_and_credits_negative()
    {
        var ledger = new Ledger();

        ledger.Post("k1", "fee", Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m));

        Assert.Equal(10m, ledger.Balance(Accounts.Cash));
        Assert.Equal(-10m, ledger.Balance(Accounts.FeeRevenue));
        Assert.True(ledger.IsInBalance());
    }

    [Fact]
    public void Same_key_and_postings_posts_once()
    {
        var ledger = new Ledger();
        Posting[] postings = [Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m)];

        var first = ledger.Post("k1", "fee", postings);
        var second = ledger.Post("k1", "fee", postings);

        Assert.Same(first, second);
        Assert.Single(ledger.Entries);
        Assert.Equal(10m, ledger.Balance(Accounts.Cash));
    }

    [Fact]
    public void Same_key_with_other_postings_is_an_error()
    {
        var ledger = new Ledger();
        ledger.Post("k1", "fee", Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m));

        Assert.Throws<LedgerException>(() =>
            ledger.Post("k1", "fee", Posting.Debit(Accounts.Cash, 11m), Posting.Credit(Accounts.FeeRevenue, 11m)));
    }
}
