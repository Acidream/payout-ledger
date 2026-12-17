using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Domain.Tests;

public class PaymentsTests
{
    private static readonly FeeSchedule Fees = FeeSchedule.Default;
    private static readonly MerchantId M1 = new("m1");

    private static ExternalId Id(string value) => new(value);

    private static Payment Capture(decimal gross) => Payment.Capture(Id("p1"), M1, gross, Fees);

    /// <summary>The merchant's available balance when the platform owes them <paramref name="owed"/>.</summary>
    private static AccountBalance Available(decimal owed)
    {
        var balance = new AccountBalance(Accounts.MerchantAvailable(M1));
        if (owed != 0)
            balance.Apply(Posting.Credit(balance.Account, owed));
        return balance;
    }

    private static Payout CreatePayout(decimal owed) => Payout.Create(Id("po1"), M1, Available(owed), Fees)!;

    [Fact]
    public void Capture_takes_the_processing_fee()
    {
        var payment = Capture(100m);

        Assert.Equal(3.20m, payment.Fee); // 2.9% + 0.30
        Assert.Equal(96.80m, payment.Net);
        Assert.Equal(0m, payment.CapturedEntry().Postings.Sum(p => p.Amount));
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
    public void Merchant_ids_cannot_break_account_codes()
    {
        Assert.Throws<DomainException>(() => new MerchantId("a:b"));
        Assert.Throws<DomainException>(() => new MerchantId(""));
        Assert.Equal("merchant:m1:available", Accounts.MerchantAvailable(M1).Code);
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
        Assert.Null(Payout.Create(Id("po1"), M1, Available(0.99m), Fees));
        Assert.Null(Payout.Create(Id("po1"), M1, Available(0m), Fees));
        Assert.Null(Payout.Create(Id("po1"), M1, Available(-115m), Fees));
        Assert.Equal(1m, CreatePayout(1m).Amount);
    }

    [Fact]
    public void Payout_is_paid_from_the_merchants_own_available_balance()
    {
        var pending = new AccountBalance(Accounts.MerchantPending(M1));
        pending.Apply(Posting.Credit(pending.Account, 50m));

        Assert.Throws<DomainException>(() => Payout.Create(Id("po1"), M1, pending, Fees));
        Assert.Throws<DomainException>(() => Payout.Create(Id("po1"), new MerchantId("m2"), Available(50m), Fees));
    }

    [Fact]
    public void Payout_cannot_be_paid_after_it_failed()
    {
        var payout = CreatePayout(50m);

        Assert.NotNull(payout.MarkFailed());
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

        var merchant = chargeback.OpenedEntry(payment).Postings.Single(p => p.Account == Accounts.MerchantAvailable(M1));
        Assert.Equal(115m, merchant.Amount); // a debit: the merchant is owed 115 less
    }
}
