using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Domain.Tests;

public class PaymentsTests
{
    private static readonly FeeSchedule Fees = FeeSchedule.Default;
    private static readonly Merchant M1 = Merchant.Register(new ExternalId("acct_1"), payoutsEnabled: true);

    private static ExternalId Id(string value) => new(value);

    private static Payment Capture(decimal gross) => Payment.Capture(Id("p1"), M1, gross, Fees);

    /// <summary>The merchant's available balance when the platform owes them <paramref name="owed"/>.</summary>
    private static AccountBalance Available(decimal owed, Merchant? merchant = null)
    {
        var balance = new AccountBalance(Accounts.MerchantAvailable((merchant ?? M1).Id));
        if (owed != 0)
            balance.Apply(Posting.Credit(balance.Account, owed));
        return balance;
    }

    private static Payout? CreatePayout(decimal owed, Merchant? merchant = null) =>
        Payout.Create(Id("po1"), merchant ?? M1, Available(owed, merchant), Fees, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Capture_takes_the_processing_fee()
    {
        var payment = Capture(100m);

        Assert.Equal(3.20m, payment.Fee); // 2.9% + 0.30
        Assert.Equal(96.80m, payment.Net);
        Assert.Equal(0m, payment.CapturedEntry().Postings.Sum(p => p.Amount));
        Assert.DoesNotContain(payment.CapturedEntry().Postings, p => p.Account == Accounts.ProcessorFees); // none charged
    }

    [Fact]
    public void Capture_books_the_processors_fee_as_an_expense_and_cash_net_of_it()
    {
        var payment = Payment.Capture(Id("p1"), M1, 100m, Fees, processorFee: 1.75m);

        Assert.Equal(
            [(Accounts.Cash, 98.25m), (Accounts.ProcessorFees, 1.75m), (Accounts.MerchantPending(M1.Id), -96.80m), (Accounts.FeeRevenue, -3.20m)],
            payment.CapturedEntry().Postings.Select(p => (p.Account, p.Amount)));
        Assert.Throws<DomainException>(() => Payment.Capture(Id("p1"), M1, 100m, Fees, processorFee: 1.755m));
    }

    [Fact]
    public void Payment_is_due_to_settle_once_its_money_is_available()
    {
        var payment = Payment.Capture(Id("p1"), M1, 100m, Fees, settlesOn: DateTimeOffset.UnixEpoch.AddDays(2));

        Assert.False(payment.IsDueToSettle(DateTimeOffset.UnixEpoch.AddDays(1)));
        Assert.True(payment.IsDueToSettle(DateTimeOffset.UnixEpoch.AddDays(2)));
        payment.Settle();
        Assert.False(payment.IsDueToSettle(DateTimeOffset.UnixEpoch.AddDays(3)));
        Assert.False(Capture(100m).IsDueToSettle(DateTimeOffset.MaxValue)); // date not known: settled by hand
    }

    [Fact]
    public void Capture_rejects_amounts_the_fee_would_eat()
    {
        Assert.Throws<DomainException>(() => Capture(0m));
        Assert.Throws<DomainException>(() => Capture(0.30m));
    }

    [Fact]
    public void Amounts_with_more_places_than_are_kept_are_refused()
    {
        Assert.Throws<DomainException>(() => Capture(100.00001m));
        Assert.Throws<DomainException>(() => Chargeback.Open(Id("cb1"), Capture(100m), 10.00001m, Fees));
        Assert.Equal(100.0001m, Capture(100.0001m).Gross);
    }

    [Fact]
    public void Outside_ids_must_be_1_to_64_characters()
    {
        Assert.Throws<DomainException>(() => Id(" "));
        Assert.Throws<DomainException>(() => Id(new string('x', 65)));
        Assert.Equal(64, Id(new string('x', 64)).Value.Length);
    }

    [Fact]
    public void Merchant_accounts_are_named_by_the_merchants_own_id()
    {
        Assert.Equal("merchant:42:available", Accounts.MerchantAvailable(42).Code);
        Assert.Equal("merchant:42:pending", Accounts.MerchantPending(42).Code);
    }

    [Fact]
    public void Fee_schedule_must_charge_whole_cents_and_have_a_positive_minimum()
    {
        Assert.Throws<DomainException>(() => new FeeSchedule(0.029m, 0.305m, 15m, 1m));
        Assert.Throws<DomainException>(() => new FeeSchedule(0.029m, 0.30m, 15.001m, 1m));
        Assert.Throws<DomainException>(() => new FeeSchedule(0.029m, 0.30m, 15m, 0m));
        Assert.Throws<DomainException>(() => new FeeSchedule(0.029m, 0.30m, 15m, -1m));
        Assert.Throws<DomainException>(() => new FeeSchedule(1m, 0.30m, 15m, 1m));
    }

    [Fact]
    public void Payout_needs_at_least_the_minimum()
    {
        Assert.Null(CreatePayout(0.99m));
        Assert.Null(CreatePayout(0m));
        Assert.Null(CreatePayout(-115m));
        Assert.Equal(1m, CreatePayout(1m)!.Amount);
    }

    [Fact]
    public void No_payout_while_the_processor_does_not_let_the_merchant_receive_money()
    {
        var restricted = Merchant.Register(new ExternalId("acct_2"), payoutsEnabled: false);

        Assert.Null(CreatePayout(50m, restricted));
        Assert.True(restricted.SetPayoutsEnabled(true));
        Assert.False(restricted.SetPayoutsEnabled(true)); // unchanged
        Assert.Equal(50m, CreatePayout(50m, restricted)!.Amount);
    }

    [Fact]
    public void Payout_is_paid_from_the_merchants_own_available_balance()
    {
        var pending = new AccountBalance(Accounts.MerchantPending(M1.Id));
        pending.Apply(Posting.Credit(pending.Account, 50m));
        var other = new AccountBalance(Accounts.MerchantAvailable(99));
        other.Apply(Posting.Credit(other.Account, 50m));

        Assert.Throws<DomainException>(() => Payout.Create(Id("po1"), M1, pending, Fees, DateTimeOffset.UnixEpoch));
        Assert.Throws<DomainException>(() => Payout.Create(Id("po1"), M1, other, Fees, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void Daily_payout_id_names_the_merchant_by_their_outside_id_and_fits_any()
    {
        var day = new DateOnly(2026, 12, 22);
        ExternalId DailyId(string merchant) => Payout.DailyId(Merchant.Register(Id(merchant), payoutsEnabled: true), day);

        Assert.Equal("po_acct_1_20261222", DailyId("acct_1").Value); // not Merchant.Id, which a new database counts from 1 again
        var longest = new string('x', ExternalId.MaxLength - 1);
        Assert.EndsWith("_20261222", DailyId(longest + "a").Value);
        Assert.NotEqual(DailyId(longest + "a"), DailyId(longest + "b"));
    }

    [Fact]
    public void Payout_cannot_be_paid_after_it_failed()
    {
        var payout = CreatePayout(50m)!;

        Assert.NotNull(payout.MarkFailed());
        Assert.Null(payout.MarkFailed()); // retry
        Assert.Throws<DomainException>(() => payout.MarkPaid());
    }

    [Fact]
    public void Payout_returned_after_it_was_paid_takes_the_money_back_into_cash()
    {
        var payout = CreatePayout(50m)!;
        payout.MarkPaid();

        var returned = payout.MarkFailed()!;

        Assert.Equal(OperationType.PayoutReturned, returned.Source.OperationType);
        Assert.Equal(
            [(Accounts.Cash, 50m), (Accounts.MerchantAvailable(M1.Id), -50m)],
            returned.Postings.Select(p => (p.Account, p.Amount)));
        Assert.Equal(PayoutStatus.Failed, payout.Status);
        Assert.Null(payout.MarkFailed()); // retry
        Assert.Throws<DomainException>(() => payout.MarkPaid());
    }

    [Fact]
    public void Chargebacks_cannot_exceed_the_payment()
    {
        var payment = Capture(100m);
        Chargeback.Open(Id("cb1"), payment, 60m, Fees);

        Assert.Throws<DomainException>(() => Chargeback.Open(Id("cb2"), payment, 50m, Fees));
        Assert.Equal(60m, payment.Disputed);
    }

    [Fact]
    public void Won_chargeback_releases_the_dispute_and_cannot_then_be_lost()
    {
        var payment = Capture(100m);
        var chargeback = Chargeback.Open(Id("cb1"), payment, 100m, Fees);

        Assert.NotNull(chargeback.Win(payment));
        Assert.Null(chargeback.Win(payment)); // retry

        Assert.Equal(0m, payment.Disputed);
        Assert.Throws<DomainException>(() => chargeback.Lose());
    }

    [Fact]
    public void Chargeback_postings_charge_amount_plus_fee_to_the_merchant()
    {
        var payment = Capture(100m);
        var chargeback = Chargeback.Open(Id("cb1"), payment, 100m, Fees);

        var merchant = chargeback.OpenedEntry(payment).Postings.Single(p => p.Account == Accounts.MerchantAvailable(M1.Id));
        Assert.Equal(115m, merchant.Amount); // a debit: the merchant is owed 115 less
    }

    [Fact]
    public void Processors_dispute_fee_is_an_expense_and_what_it_gives_back_on_a_win_reduces_it()
    {
        var payment = Capture(100m);
        var chargeback = Chargeback.Open(Id("cb1"), payment, 100m, Fees, processorFee: 20m);

        Assert.Equal(
            [(Accounts.MerchantAvailable(M1.Id), 115m), (Accounts.ProcessorFees, 20m), (Accounts.Cash, -120m), (Accounts.FeeRevenue, -15m)],
            chargeback.OpenedEntry(payment).Postings.Select(p => (p.Account, p.Amount)));
        Assert.Throws<DomainException>(() => chargeback.Win(payment, processorFeeReturned: 25m)); // more than it charged

        Assert.Equal(
            [(Accounts.Cash, 120m), (Accounts.MerchantAvailable(M1.Id), -100m), (Accounts.ProcessorFees, -20m)],
            chargeback.Win(payment, processorFeeReturned: 20m)!.Postings.Select(p => (p.Account, p.Amount)));
    }
}
