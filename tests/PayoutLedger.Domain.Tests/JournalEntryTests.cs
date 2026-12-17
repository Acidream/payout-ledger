using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Tests;

public class JournalEntryTests
{
    private static JournalEntry Create(params Posting[] postings) =>
        JournalEntry.Create(EntrySource.Capture(1), "test", DateTimeOffset.UnixEpoch, postings);

    [Fact]
    public void Source_gives_the_operation_and_its_ids()
    {
        var entry = JournalEntry.Create(EntrySource.ChargebackWon(chargebackId: 3, paymentId: 1), "test",
            DateTimeOffset.UnixEpoch, [Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m)]);

        Assert.Equal(
            (OperationType.ChargebackWon, 1L, (long?)null, 3L),
            (entry.OperationType, entry.PaymentId, entry.PayoutId, entry.ChargebackId));
        Assert.Throws<DomainException>(() => EntrySource.Payout(0)); // not added to the store yet
    }

    [Fact]
    public void Rejects_an_entry_that_does_not_balance()
    {
        var error = Assert.Throws<DomainException>(() =>
            Create(Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 9m)));

        Assert.Contains("does not balance", error.Message);
    }

    [Fact]
    public void Rejects_zero_postings_and_single_postings()
    {
        Assert.Throws<DomainException>(() => Create(Posting.Debit(Accounts.Cash, 0m), Posting.Credit(Accounts.FeeRevenue, 0m)));
        Assert.Throws<DomainException>(() => Create(Posting.Debit(Accounts.Cash, 10m)));
    }

    [Fact]
    public void Debits_are_positive_and_credits_negative_and_lines_are_numbered()
    {
        var entry = Create(Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m));

        Assert.Equal([10m, -10m], entry.Postings.Select(p => p.Amount));
        Assert.Equal([1, 2], entry.Postings.Select(p => p.Line));
    }

    [Fact]
    public void Same_postings_in_another_order_are_the_same()
    {
        var entry = Create(Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m));

        Assert.True(entry.HasSamePostings([Posting.Credit(Accounts.FeeRevenue, 10m), Posting.Debit(Accounts.Cash, 10m)]));
        Assert.False(entry.HasSamePostings([Posting.Debit(Accounts.Cash, 11m), Posting.Credit(Accounts.FeeRevenue, 11m)]));
    }

    [Fact]
    public void Balance_adds_signed_postings_of_its_own_account_only()
    {
        var cash = new AccountBalance(Accounts.Cash);

        cash.Apply(Posting.Debit(Accounts.Cash, 10m));
        cash.Apply(Posting.Credit(Accounts.Cash, 4m));

        Assert.Equal(6m, cash.Balance);
        Assert.Throws<DomainException>(() => cash.Apply(Posting.Debit(Accounts.FeeRevenue, 1m)));
    }
}
