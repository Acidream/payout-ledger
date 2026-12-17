using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Domain.Tests;

public class PaymentsTests
{
    private static readonly FeeSchedule Fees = FeeSchedule.Default;

    [Fact]
    public void Capture_takes_the_processing_fee()
    {
        var payment = Payment.Capture("p1", "m1", 100m, Fees);

        Assert.Equal(3.20m, payment.Fee); // 2.9% + 0.30
        Assert.Equal(96.80m, payment.Net);
        Assert.Equal(0m, payment.CapturePostings().Sum(p => p.Amount));
    }

    [Fact]
    public void Capture_rejects_amounts_the_fee_would_eat()
    {
        Assert.Throws<DomainException>(() => Payment.Capture("p1", "m1", 0m, Fees));
        Assert.Throws<DomainException>(() => Payment.Capture("p1", "m1", 0.30m, Fees));
    }

    [Fact]
    public void Outside_ids_must_be_1_to_64_characters()
    {
        Assert.Throws<DomainException>(() => Payment.Capture(" ", "m1", 100m, Fees));
        Assert.Throws<DomainException>(() => Payout.Create(new string('x', 65), "m1", 100m, Fees));
        Assert.Equal(64, Payment.Capture(new string('x', 64), "m1", 100m, Fees).ExternalId.Length);
    }

    [Fact]
    public void Payout_needs_at_least_the_minimum()
    {
        Assert.Null(Payout.Create("po1", "m1", 0.99m, Fees));
        Assert.Null(Payout.Create("po1", "m1", -115m, Fees));
        Assert.Equal(1m, Payout.Create("po1", "m1", 1m, Fees)!.Amount);
    }

    [Fact]
    public void Payout_cannot_be_paid_after_it_failed()
    {
        var payout = Payout.Create("po1", "m1", 50m, Fees)!;

        Assert.True(payout.MarkFailed());
        Assert.False(payout.MarkFailed()); // retry
        Assert.Throws<DomainException>(() => payout.MarkPaid());
    }

    [Fact]
    public void Chargebacks_cannot_exceed_the_payment()
    {
        var payment = Payment.Capture("p1", "m1", 100m, Fees);
        Chargeback.Open("cb1", payment, 60m, Fees);

        Assert.Throws<DomainException>(() => Chargeback.Open("cb2", payment, 50m, Fees));
        Assert.Equal(60m, payment.Disputed);
    }

    [Fact]
    public void Won_chargeback_releases_the_dispute_and_cannot_then_be_lost()
    {
        var payment = Payment.Capture("p1", "m1", 100m, Fees);
        var chargeback = Chargeback.Open("cb1", payment, 100m, Fees);

        Assert.True(chargeback.Win(payment));
        Assert.False(chargeback.Win(payment)); // retry

        Assert.Equal(0m, payment.Disputed);
        Assert.Throws<DomainException>(() => chargeback.Lose());
    }

    [Fact]
    public void Chargeback_postings_charge_amount_plus_fee_to_the_merchant()
    {
        var payment = Payment.Capture("p1", "m1", 100m, Fees);
        var chargeback = Chargeback.Open("cb1", payment, 100m, Fees);

        var merchant = chargeback.OpenedPostings().Single(p => p.Account == Ledger.Accounts.MerchantAvailable("m1"));
        Assert.Equal(115m, merchant.Amount); // a debit: the merchant is owed 115 less
    }
}
