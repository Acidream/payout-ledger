using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.IntegrationTests;

/// <summary>
/// Use cases that run at the same time, each in its own scope and connection, like parallel
/// requests or worker processes. <see cref="SlowReads"/> makes them all read before any saves.
/// </summary>
public class ConcurrencyTests : IAsyncLifetime
{
    private const string M = "m1";
    private readonly SqlServerLedger _ledger =
        new(services => SlowReads.Decorate(services, TimeSpan.FromMilliseconds(30)));

    public Task InitializeAsync() => _ledger.InitializeAsync();
    public Task DisposeAsync() => _ledger.DisposeAsync();

    private Task Sale(string id, decimal amount) => _ledger.Run(async s =>
    {
        await s.RecordCaptureAsync(id, M, amount);
        await s.SettleAsync(id);
    });

    /// <summary>Starts all use cases at once; returns each one's exception, or null if it succeeded.</summary>
    private Task<Exception?[]> AtOnce(params Func<Application.PaymentsService, Task>[] useCases) =>
        Task.WhenAll(useCases.Select(useCase => Task.Run(async () =>
        {
            try
            {
                await _ledger.Run(useCase);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        })));

    private async Task<(OperationType Type, long? Id)[]> JournalSources() =>
        (await _ledger.Run(s => s.GetJournalAsync()))
            .Select(e => (e.OperationType, e.ChargebackId ?? e.PayoutId ?? e.PaymentId))
            .ToArray();

    [Fact]
    public async Task Concurrent_payouts_pay_the_balance_only_once()
    {
        // Guarded by the lock on the balance row: without it all 10 would read 96.80.
        // Pay out once first, so every balance row exists: otherwise the first payout's racers
        // collide on inserting the payouts-in-transit row and that, not the lock, stops them.
        await Sale("p0", 50m);
        await _ledger.Run(s => s.CreatePayoutAsync("po0", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po0"));
        await Sale("p1", 100m);

        var payouts = await Task.WhenAll(Enumerable.Range(1, 10)
            .Select(i => Task.Run(() => _ledger.Run(s => s.CreatePayoutAsync($"po{i}", M)))));

        Assert.Single(payouts, p => p is not null);
        Assert.Equal(0m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
    }

    [Fact]
    public async Task Confirm_and_fail_of_one_payout_at_once_only_one_wins()
    {
        // Guarded by the payout's version: both read "in transit"; the second to save must lose,
        // or the money would be both paid out and given back to the merchant.
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));

        var errors = await AtOnce(s => s.ConfirmPayoutAsync("po1"), s => s.FailPayoutAsync("po1"));

        Assert.Single(errors, e => e is null);
        Assert.IsType<DomainException>(Assert.Single(errors, e => e is not null));

        var payout = await _ledger.Run(s => s.GetPayoutAsync("po1"));
        var sources = await JournalSources();
        Assert.Equal(payout.Status == PayoutStatus.Paid, sources.Contains((OperationType.PayoutPaid, payout.Id)));
        Assert.Equal(payout.Status == PayoutStatus.Failed, sources.Contains((OperationType.PayoutFailed, payout.Id)));
        Assert.Equal(payout.Status == PayoutStatus.Paid ? 0m : 96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Two_chargebacks_on_one_payment_at_once_cannot_exceed_it()
    {
        // Guarded by the payment's version: each alone fits in 100.00, together they do not.
        await Sale("p1", 100m);

        var errors = await AtOnce(
            s => s.OpenChargebackAsync("cb1", "p1", 60m),
            s => s.OpenChargebackAsync("cb2", "p1", 50m));

        Assert.Single(errors, e => e is null);
        Assert.IsType<DomainException>(Assert.Single(errors, e => e is not null));

        var opened = Assert.Single(await JournalSources(), s => s.Type == OperationType.ChargebackOpened);
        var cb1 = await _ledger.Run(async s =>
        {
            try { return await s.GetChargebackAsync("cb1"); }
            catch (NotFoundException) { return null; }
        });
        var winner = opened.Id == cb1?.Id ? 60m : 50m;
        Assert.Equal(winner, (await _ledger.Run(s => s.GetPaymentAsync("p1"))).Disputed);
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Win_and_lose_of_one_chargeback_at_once_only_one_wins()
    {
        // Guarded by the chargeback's version: a dispute is either won or lost, never both.
        await Sale("p1", 100m);
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m));

        var errors = await AtOnce(s => s.WinChargebackAsync("cb1"), s => s.LoseChargebackAsync("cb1"));

        Assert.Single(errors, e => e is null);
        Assert.IsType<DomainException>(Assert.Single(errors, e => e is not null));

        var chargeback = await _ledger.Run(s => s.GetChargebackAsync("cb1"));
        var status = chargeback.Status;
        Assert.NotEqual(ChargebackStatus.Open, status);
        Assert.Equal(status == ChargebackStatus.Won, (await JournalSources()).Contains((OperationType.ChargebackWon, chargeback.Id)));
        Assert.Equal(status == ChargebackStatus.Won ? 0m : 100m, (await _ledger.Run(s => s.GetPaymentAsync("p1"))).Disputed);
    }
}
