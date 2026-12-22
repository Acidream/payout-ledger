using Microsoft.EntityFrameworkCore;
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

    public async Task InitializeAsync()
    {
        await _ledger.InitializeAsync();
        await _ledger.Run(s => s.RegisterMerchantAsync(M, payoutsEnabled: true));
    }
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
    public async Task Same_capture_delivered_at_once_posts_once()
    {
        // Guarded by the unique ExternalId: all read "no payment p1 yet" and insert it; the losers
        // hit the index, run again, find p1 and return it. Captured once first, so the balance rows
        // exist and the racers collide on the payment, not on creating those.
        await _ledger.Run(s => s.RecordCaptureAsync("p0", M, 100m));

        var captures = await Task.WhenAll(Enumerable.Range(1, 5)
            .Select(_ => Task.Run(() => _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m)))));

        Assert.Single(captures.Select(p => (p.Id, p.ExternalId)).Distinct());
        Assert.Equal(2, (await _ledger.Run(s => s.GetJournalAsync())).Count);
        Assert.Equal(2 * 96.80m, await _ledger.Run(s => s.GetPendingBalanceAsync(M)));
    }

    [Fact]
    public async Task Unit_chosen_as_deadlock_victim_is_run_again()
    {
        // The use cases lock balances in code order, so they do not deadlock on them; these two
        // units lock two balances in opposite orders on purpose. Each holds one and waits for the
        // other: SQL Server picks a victim and rolls it back, and the store runs it again.
        await Sale("p1", 100m); // so both balance rows exist
        var attempts = 0;
        TaskCompletionSource[] holding = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];

        Task<int> Unit(int me, Account first, Account second) => _ledger.RunStore(store => store.InTransactionAsync(async ct =>
        {
            Interlocked.Increment(ref attempts);
            await store.LockBalanceAsync(first, ct);
            holding[me].TrySetResult();
            await holding[1 - me].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await store.LockBalanceAsync(second, ct);
            return 0;
        }, CancellationToken.None));

        await Task.WhenAll(
            Task.Run(() => Unit(0, Accounts.Cash, Accounts.FeeRevenue)),
            Task.Run(() => Unit(1, Accounts.FeeRevenue, Accounts.Cash)));

        Assert.Equal(3, attempts); // both finished, one of them on its second run
    }

    [Fact]
    public async Task Unit_chosen_as_deadlock_victim_while_it_saves_is_run_again()
    {
        // The same, but the victim is hit in SaveChanges, whose errors EF Core wraps once more. The
        // unit holds the cash balance and saves the merchant; the other holds the merchant, wants the
        // cash balance, and has the higher priority, so it is always the unit that is rolled back.
        await Sale("p1", 100m);
        var attempts = 0;
        var unitHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var unit = Task.Run(() => _ledger.RunStore(store => store.InTransactionAsync(async ct =>
        {
            attempts++;
            await store.LockBalanceAsync(Accounts.Cash, ct);
            var merchant = (await store.FindMerchantAsync(new ExternalId(M), ct))!; // before the other locks it
            merchant.SetPayoutsEnabled(false);
            unitHolds.TrySetResult();
            await otherHolds.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return 0;
        }, CancellationToken.None)));

        await unitHolds.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await _ledger.RunDb(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY HIGH; UPDATE Merchants SET PayoutsEnabled = PayoutsEnabled");
            otherHolds.SetResult();
            await db.Database.ExecuteSqlRawAsync("UPDATE AccountBalances SET Balance = Balance WHERE Account = 'platform:cash'; SET DEADLOCK_PRIORITY NORMAL");
            await transaction.CommitAsync();
            return 0;
        });
        await unit;

        Assert.Equal(2, attempts);
        Assert.False((await _ledger.Run(s => s.GetMerchantAsync(M))).PayoutsEnabled);
    }

    [Fact]
    public async Task Confirm_and_fail_of_one_payout_at_once_return_the_money_once()
    {
        // Guarded by the payout's version: both read "in transit", and the second to save runs again on
        // what the first left. Fail first: confirming is refused. Confirm first: the payout is returned
        // after it was paid. Either way it ends failed, with the money back once.
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));

        var errors = await AtOnce(s => s.ConfirmPayoutAsync("po1"), s => s.FailPayoutAsync("po1"));

        var confirmed = errors[0] is null;
        if (!confirmed)
            Assert.IsType<DomainException>(errors[0]);
        Assert.Null(errors[1]);

        var payout = await _ledger.Run(s => s.GetPayoutAsync("po1"));
        Assert.Equal(PayoutStatus.Failed, payout.Status);
        var sources = await JournalSources();
        Assert.Equal(confirmed, sources.Contains((OperationType.PayoutPaid, payout.Id)));
        Assert.Equal(confirmed, sources.Contains((OperationType.PayoutReturned, payout.Id)));
        Assert.Equal(!confirmed, sources.Contains((OperationType.PayoutFailed, payout.Id)));
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        Assert.Equal(100m, await _ledger.Run(s => s.GetLedgerBalanceAsync(Accounts.Cash)));
        Assert.Empty(await _ledger.Run(s => s.FindBalanceMismatchesAsync()));
    }

    [Fact]
    public async Task Units_of_one_scope_see_what_others_posted_in_between()
    {
        // The settle and payout jobs run many units in one scope. Each must lock and read the balance
        // again: one kept from the unit before would overwrite the chargeback.
        await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m));
        await _ledger.Run(s => s.RecordCaptureAsync("p2", M, 100m));

        await _ledger.Run(async job =>
        {
            await job.SettleAsync("p1");
            await _ledger.Run(webhook => webhook.OpenChargebackAsync("cb1", "p1", 100m));
            await job.SettleAsync("p2");
        });

        Assert.Equal(2 * 96.80m - 115m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        Assert.Empty(await _ledger.Run(s => s.FindBalanceMismatchesAsync()));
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
