namespace PayoutLedger.Tests;

public class PaymentsBookTests
{
    private const string M = "m1";
    private readonly PaymentsBook _book = new(new Ledger(), FeeSchedule.Default);

    private decimal Available => _book.AvailableBalance(M);

    private decimal LedgerBalance(Account account) =>
        _book.Balances().Where(b => b.Account == account).Sum(b => b.Balance);

    private void Sale(string id, decimal amount)
    {
        _book.RecordCapture(id, M, amount);
        _book.Settle(id);
    }

    [Fact]
    public void Capture_holds_net_as_pending_and_keeps_the_fee()
    {
        var payment = _book.RecordCapture("p1", M, 100m);

        Assert.Equal(3.20m, payment.Fee);                         // 2.9% + 0.30
        Assert.Equal(96.80m, _book.PendingBalance(M));
        Assert.Equal(0m, Available);
        Assert.Equal(-3.20m, LedgerBalance(Accounts.FeeRevenue));  // revenue is a credit
    }

    [Fact]
    public void Retried_capture_and_settle_post_once()
    {
        Sale("p1", 100m);
        Sale("p1", 100m);

        Assert.Equal(2, _book.Entries().Count);
        Assert.Equal(96.80m, Available);
    }

    [Fact]
    public void Payout_takes_the_whole_available_balance()
    {
        Sale("p1", 100m);

        var payout = _book.CreatePayout("po1", M);
        _book.ConfirmPayout("po1");

        Assert.Equal(96.80m, payout!.Amount);
        Assert.Equal(PayoutStatus.Paid, payout.Status);
        Assert.Equal(0m, Available);
        Assert.Equal(0m, LedgerBalance(Accounts.PayoutsInTransit));
    }

    [Fact]
    public void Failed_payout_returns_the_money_to_the_merchant()
    {
        Sale("p1", 100m);
        _book.CreatePayout("po1", M);

        _book.FailPayout("po1");

        Assert.Equal(96.80m, Available);
        Assert.Throws<InvalidOperationException>(() => _book.ConfirmPayout("po1"));
    }

    [Fact]
    public void Chargeback_after_payout_makes_the_balance_negative_and_blocks_payouts()
    {
        Sale("p1", 100m);
        _book.CreatePayout("po1", M);
        _book.ConfirmPayout("po1");

        _book.OpenChargeback("cb1", "p1", 100m);

        Assert.Equal(-115m, Available);                            // amount + 15.00 fee
        Assert.Null(_book.CreatePayout("po2", M));
    }

    [Fact]
    public void Later_sales_pay_back_a_negative_balance_before_any_payout()
    {
        Sale("p1", 100m);
        _book.CreatePayout("po1", M);
        _book.OpenChargeback("cb1", "p1", 100m);

        Sale("p2", 200m);                                          // net 193.90

        Assert.Equal(78.90m, Available);
        Assert.Equal(78.90m, _book.CreatePayout("po2", M)!.Amount);
    }

    [Fact]
    public void Won_chargeback_returns_the_amount_but_not_the_fee()
    {
        Sale("p1", 100m);
        _book.OpenChargeback("cb1", "p1", 100m);

        _book.WinChargeback("cb1");
        _book.WinChargeback("cb1");                                // retry is harmless

        Assert.Equal(96.80m - 15m, Available);
        Assert.Equal(0m, _book.GetPayment("p1").Disputed);
    }

    [Fact]
    public void Lost_chargeback_posts_nothing_more()
    {
        Sale("p1", 100m);
        _book.OpenChargeback("cb1", "p1", 100m);
        var entries = _book.Entries().Count;

        _book.LoseChargeback("cb1");

        Assert.Equal(entries, _book.Entries().Count);
        Assert.Equal(ChargebackStatus.Lost, _book.GetChargeback("cb1").Status);
        Assert.Throws<InvalidOperationException>(() => _book.WinChargeback("cb1"));
    }

    [Fact]
    public void Chargebacks_cannot_exceed_the_payment()
    {
        Sale("p1", 100m);
        _book.OpenChargeback("cb1", "p1", 60m);

        Assert.Throws<InvalidOperationException>(() => _book.OpenChargeback("cb2", "p1", 50m));
    }

    [Fact]
    public void Concurrent_payouts_pay_the_balance_only_once()
    {
        Sale("p1", 100m);

        var payouts = Enumerable.Range(1, 20)
            .AsParallel()
            .Select(i => _book.CreatePayout($"po{i}", M))
            .ToArray();

        Assert.Single(payouts, p => p is not null);
        Assert.Equal(0m, Available);
    }

    [Fact]
    public void Ledger_stays_in_balance_through_every_flow()
    {
        Sale("p1", 100m);
        Sale("p2", 250m);
        _book.CreatePayout("po1", M);
        _book.ConfirmPayout("po1");
        _book.OpenChargeback("cb1", "p2", 250m);
        Sale("p3", 400m);
        _book.WinChargeback("cb1");
        _book.CreatePayout("po2", M);
        _book.FailPayout("po2");

        Assert.True(_book.IsInBalance());
    }
}
