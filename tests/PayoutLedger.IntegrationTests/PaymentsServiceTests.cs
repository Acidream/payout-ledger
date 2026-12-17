using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.IntegrationTests;

public class PaymentsServiceTests : IAsyncLifetime
{
    private const string M = "m1";
    private readonly SqlServerLedger _ledger = new();

    public Task InitializeAsync() => _ledger.InitializeAsync();
    public Task DisposeAsync() => _ledger.DisposeAsync();

    private Task<decimal> Available() => _ledger.Run(s => s.GetAvailableBalanceAsync(M));

    private Task<decimal> LedgerBalance(Account account) =>
        _ledger.Run(async s => (await s.GetBalancesAsync()).Where(b => b.Account == account).Sum(b => b.Balance));

    private Task Sale(string id, decimal amount) => _ledger.Run(async s =>
    {
        await s.RecordCaptureAsync(id, M, amount);
        await s.SettleAsync(id);
    });

    [Fact]
    public async Task Capture_holds_net_as_pending_and_keeps_the_fee()
    {
        await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m));

        Assert.Equal(96.80m, await _ledger.Run(s => s.GetPendingBalanceAsync(M)));
        Assert.Equal(0m, await Available());
        Assert.Equal(-3.20m, await LedgerBalance(Accounts.FeeRevenue)); // revenue is a credit
    }

    [Fact]
    public async Task Journal_reads_back_with_postings_in_order()
    {
        await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m));

        var entry = Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));
        Assert.Equal("capture:p1", entry.IdempotencyKey);
        Assert.Equal(
            [(Accounts.Cash, 100m), (Accounts.MerchantPending(M), -96.80m), (Accounts.FeeRevenue, -3.20m)],
            entry.Postings.OrderBy(p => p.Line).Select(p => (p.Account, p.Amount)));
    }

    [Fact]
    public async Task Retried_capture_and_settle_post_once()
    {
        await Sale("p1", 100m);
        await Sale("p1", 100m);

        Assert.Equal(2, (await _ledger.Run(s => s.GetJournalAsync())).Count);
        Assert.Equal(96.80m, await Available());
    }

    [Fact]
    public async Task Capture_retried_with_other_data_is_refused()
    {
        await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m));

        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.RecordCaptureAsync("p1", M, 101m)));
    }

    [Fact]
    public async Task Failed_use_case_saves_nothing()
    {
        await Sale("p1", 100m);

        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 500m)));

        Assert.Equal(96.80m, await Available());
        await Assert.ThrowsAsync<NotFoundException>(() => _ledger.Run(s => s.GetChargebackAsync("cb1")));
    }

    [Fact]
    public async Task Payout_takes_the_whole_available_balance()
    {
        await Sale("p1", 100m);

        var payout = await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po1"));

        Assert.Equal(96.80m, payout!.Amount);
        Assert.Equal(PayoutStatus.Paid, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(0m, await Available());
        Assert.Equal(0m, await LedgerBalance(Accounts.PayoutsInTransit));
    }

    [Fact]
    public async Task Failed_payout_returns_the_money_to_the_merchant()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));

        await _ledger.Run(s => s.FailPayoutAsync("po1"));

        Assert.Equal(96.80m, await Available());
        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.ConfirmPayoutAsync("po1")));
    }

    [Fact]
    public async Task Chargeback_after_payout_makes_the_balance_negative_and_blocks_payouts()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po1"));

        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m));

        Assert.Equal(-115m, await Available()); // amount + 15.00 fee
        Assert.Null(await _ledger.Run(s => s.CreatePayoutAsync("po2", M)));
    }

    [Fact]
    public async Task Later_sales_pay_back_a_negative_balance_before_any_payout()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m));

        await Sale("p2", 200m); // net 193.90

        Assert.Equal(78.90m, await Available());
        Assert.Equal(78.90m, (await _ledger.Run(s => s.CreatePayoutAsync("po2", M)))!.Amount);
    }

    [Fact]
    public async Task Won_chargeback_returns_the_amount_but_not_the_fee()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m));

        await _ledger.Run(s => s.WinChargebackAsync("cb1"));
        await _ledger.Run(s => s.WinChargebackAsync("cb1")); // retry is harmless

        Assert.Equal(96.80m - 15m, await Available());
        Assert.Equal(0m, (await _ledger.Run(s => s.GetPaymentAsync("p1"))).Disputed);
    }

    [Fact]
    public async Task Lost_chargeback_posts_nothing_more()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m));
        var entries = (await _ledger.Run(s => s.GetJournalAsync())).Count;

        await _ledger.Run(s => s.LoseChargebackAsync("cb1"));

        Assert.Equal(entries, (await _ledger.Run(s => s.GetJournalAsync())).Count);
        Assert.Equal(ChargebackStatus.Lost, (await _ledger.Run(s => s.GetChargebackAsync("cb1"))).Status);
        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.WinChargebackAsync("cb1")));
    }

    [Fact]
    public async Task Same_capture_delivered_concurrently_posts_once()
    {
        // All 10 see "no payment p1 yet" and insert it; the losers hit the primary key, run
        // again, find p1 and return it.
        var captures = await Task.WhenAll(Enumerable.Range(1, 10)
            .Select(_ => Task.Run(() => _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m)))));

        Assert.All(captures, p => Assert.Equal("p1", p.Id));
        Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetPendingBalanceAsync(M)));
    }

    [Fact]
    public async Task Ledger_stays_in_balance_through_every_flow()
    {
        await Sale("p1", 100m);
        await Sale("p2", 250m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po1"));
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p2", 250m));
        await Sale("p3", 400m);
        await _ledger.Run(s => s.WinChargebackAsync("cb1"));
        await _ledger.Run(s => s.CreatePayoutAsync("po2", M));
        await _ledger.Run(s => s.FailPayoutAsync("po2"));

        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }
}
