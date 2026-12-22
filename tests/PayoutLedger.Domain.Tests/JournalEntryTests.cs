using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Tests;

public class JournalEntryTests
{
    private static readonly Posting[] TenToFees = [Posting.Debit(Accounts.Cash, 10m), Posting.Credit(Accounts.FeeRevenue, 10m)];

    private static JournalEntry Create(params Posting[] postings) => Create(EntrySource.Capture(1), postings);

    private static JournalEntry Create(EntrySource source, params Posting[] postings) =>
        JournalEntry.Create(new EntryToPost(source, "test", postings), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Source_gives_the_operation_and_its_ids()
    {
        var entry = Create(EntrySource.ChargebackWon(chargebackId: 3, paymentId: 1), TenToFees);

        Assert.Equal(
            (OperationType.ChargebackWon, 1L, (long?)null, 3L),
            (entry.OperationType, entry.PaymentId, entry.PayoutId, entry.ChargebackId));
        Assert.Throws<DomainException>(() => Create(EntrySource.Payout(0), TenToFees)); // not added to the store yet
    }

    [Fact]
    public void Every_operation_names_its_rows()
    {
        Assert.All(Enum.GetValues<OperationType>(), operation => Assert.NotEqual(0, (int)EntrySource.RowsNamedBy(operation)));
        Assert.Equal(SourceRows.Payment | SourceRows.Chargeback, EntrySource.RowsNamedBy(OperationType.ChargebackOpened));
    }

    [Fact]
    public void Adjustment_needs_two_accounts_a_positive_amount_and_a_reason()
    {
        static Adjustment Record(Account credit, decimal amount, string reason) =>
            Adjustment.Record(new ExternalId("adj_1"), Accounts.ProcessorFees, credit, amount, reason, DateTimeOffset.UnixEpoch);

        Assert.Equal(2m, Record(Accounts.Cash, 2m, "Monthly fee").Amount);
        Assert.Throws<DomainException>(() => Record(Accounts.ProcessorFees, 2m, "Monthly fee"));
        Assert.Throws<DomainException>(() => Record(Accounts.Cash, -2m, "Monthly fee"));
        Assert.Throws<DomainException>(() => Record(Accounts.Cash, 2m, " "));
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
