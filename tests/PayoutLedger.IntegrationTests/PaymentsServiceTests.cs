using Microsoft.Data.SqlClient;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using Microsoft.EntityFrameworkCore;
using PayoutLedger.Domain.Payments;
using PayoutLedger.Infrastructure.Persistence;

namespace PayoutLedger.IntegrationTests;

public class PaymentsServiceTests : IAsyncLifetime
{
    private const string M = "m1";
    private readonly SqlServerLedger _ledger = new();

    public async Task InitializeAsync()
    {
        await _ledger.InitializeAsync();
        await _ledger.Run(s => s.RegisterMerchantAsync(M, payoutsEnabled: true));
    }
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
        var payment = await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m));
        var merchant = await _ledger.Run(s => s.GetMerchantAsync(M));

        var entry = Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));
        Assert.Equal((OperationType.Capture, (long?)payment.Id), (entry.OperationType, entry.PaymentId));
        Assert.Equal(
            [(Accounts.Cash, 100m), (Accounts.MerchantPending(merchant.Id), -96.80m), (Accounts.FeeRevenue, -3.20m)],
            entry.Postings.OrderBy(p => p.Line).Select(p => (p.Account, p.Amount)));
    }

    [Fact]
    public async Task Each_entry_names_its_operation_and_the_rows_it_posted_for()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po1"));
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 40m));
        await _ledger.Run(s => s.WinChargebackAsync("cb1"));
        var p1 = (await _ledger.Run(s => s.GetPaymentAsync("p1"))).Id;
        var po1 = (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Id;
        var cb1 = (await _ledger.Run(s => s.GetChargebackAsync("cb1"))).Id;

        Assert.Equal(
            [
                (OperationType.Capture, p1, null, null),
                (OperationType.Settle, p1, null, null),
                (OperationType.Payout, null, po1, null),
                (OperationType.PayoutPaid, null, po1, null),
                (OperationType.ChargebackOpened, p1, null, cb1),
                (OperationType.ChargebackWon, p1, null, cb1),
            ],
            (await _ledger.Run(s => s.GetJournalAsync()))
                .Select(e => (e.OperationType, e.PaymentId, e.PayoutId, e.ChargebackId)));
    }

    [Fact]
    public async Task Database_itself_refuses_a_second_entry_and_one_without_its_row()
    {
        var p1 = (await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m))).Id;
        await using var sql = new SqlConnection(_ledger.ConnectionString);
        await sql.OpenAsync();

        async Task<SqlException> Insert(int type, long? paymentId) =>
            await Assert.ThrowsAsync<SqlException>(async () =>
            {
                await using var insert = new SqlCommand(
                    "INSERT INTO JournalEntries (OperationTypeId, PaymentId, Description, PostedAt) " +
                    "VALUES (@type, @payment, 'by hand', SYSDATETIMEOFFSET())", sql);
                insert.Parameters.AddWithValue("@type", type);
                insert.Parameters.AddWithValue("@payment", (object?)paymentId ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync();
            });

        Assert.Equal(2601, (await Insert((int)OperationType.Capture, p1)).Number); // posted already
        Assert.Contains("CK_JournalEntries_Source", (await Insert((int)OperationType.Capture, null)).Message);
        Assert.Equal(547, (await Insert(99, p1)).Number); // no such operation type

        await using var names = new SqlCommand("SELECT Name FROM OperationTypes ORDER BY Id", sql);
        await using var reader = await names.ExecuteReaderAsync();
        var read = new List<string>();
        while (await reader.ReadAsync())
            read.Add(reader.GetString(0));
        Assert.Equal(Enum.GetNames<OperationType>(), read);
    }

    [Fact]
    public async Task Ids_that_differ_only_in_case_are_different_payments()
    {
        await _ledger.Run(s => s.RecordCaptureAsync("pi_aB", M, 100m));
        await _ledger.Run(s => s.RecordCaptureAsync("pi_Ab", M, 50m));

        Assert.Equal(100m, (await _ledger.Run(s => s.GetPaymentAsync("pi_aB"))).Gross);
        Assert.Equal(50m, (await _ledger.Run(s => s.GetPaymentAsync("pi_Ab"))).Gross);
    }

    [Fact]
    public async Task Adjustment_posts_a_correction_once()
    {
        await Sale("p1", 100m);

        await _ledger.Run(s => s.RecordAdjustmentAsync("adj_1", "platform:processor_fees", "platform:cash", 2m, "Stripe's monthly fee"));
        await _ledger.Run(s => s.RecordAdjustmentAsync("adj_1", "platform:processor_fees", "platform:cash", 2m, "Stripe's monthly fee")); // entered twice
        await _ledger.Run(s => s.RecordAdjustmentAsync("adj_2", $"{M}:available", "platform:cash", 10m, "Refund of p1")); // another one

        Assert.Equal(2m, await LedgerBalance(Accounts.ProcessorFees));
        Assert.Equal(88m, await LedgerBalance(Accounts.Cash));
        Assert.Equal(86.80m, await Available());
        var entries = (await _ledger.Run(s => s.GetJournalAsync())).Where(e => e.OperationType == OperationType.Adjustment).ToList();
        Assert.Equal(["Adjustment adj_1: Stripe's monthly fee", "Adjustment adj_2: Refund of p1"], entries.Select(e => e.Description));
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
        Assert.Empty(await _ledger.Run(s => s.FindBalanceMismatchesAsync()));
    }

    [Fact]
    public async Task Adjustment_with_other_data_or_an_unknown_account_is_refused()
    {
        await _ledger.Run(s => s.RecordAdjustmentAsync("adj_1", "platform:bank", "platform:cash", 2m, "Withdrawn"));

        Task Adjust(string id, string debit, decimal amount) =>
            _ledger.Run(s => s.RecordAdjustmentAsync(id, debit, "platform:cash", amount, "Withdrawn"));
        await Assert.ThrowsAsync<DomainException>(() => Adjust("adj_1", "platform:bank", 3m));
        await Assert.ThrowsAsync<DomainException>(() => Adjust("adj_2", "platform:csah", 2m));
        await Assert.ThrowsAsync<NotFoundException>(() => Adjust("adj_2", "acct_unknown:available", 2m));
        Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));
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
    public async Task Payout_retried_for_another_merchant_is_refused()
    {
        await _ledger.Run(s => s.RegisterMerchantAsync("m2", payoutsEnabled: true));
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));

        Assert.NotNull(await _ledger.Run(s => s.CreatePayoutAsync("po1", M))); // a plain retry returns it
        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.CreatePayoutAsync("po1", "m2")));
    }

    [Fact]
    public async Task Chargeback_retried_with_other_data_is_refused()
    {
        await Sale("p1", 100m);
        await Sale("p2", 100m);
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 40m));

        Assert.Equal(40m, (await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 40m))).Amount); // a plain retry
        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 50m)));
        await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.OpenChargebackAsync("cb1", "p2", 40m)));
        Assert.Equal(2 * 96.80m - 55m, await Available()); // two sales, one chargeback of 40 + 15 fee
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
    public async Task Sale_for_an_unknown_merchant_is_refused()
    {
        var error = await Assert.ThrowsAsync<DomainException>(() => _ledger.Run(s => s.RecordCaptureAsync("p1", "acct_unknown", 100m)));

        Assert.Contains("unknown merchant", error.Message);
    }

    [Fact]
    public async Task Merchant_registered_again_is_returned_as_it_is()
    {
        var first = await _ledger.Run(s => s.RegisterMerchantAsync("m2", payoutsEnabled: false));
        var again = await _ledger.Run(s => s.RegisterMerchantAsync("m2", payoutsEnabled: true));

        Assert.Equal((first.Id, false), (again.Id, again.PayoutsEnabled));
    }

    [Fact]
    public async Task Processor_fee_is_an_expense_and_cash_is_what_the_processor_holds()
    {
        await _ledger.Run(s => s.RecordCaptureAsync("p1", M, 100m, processorFee: 1.75m));
        await _ledger.Run(s => s.OpenChargebackAsync("cb1", "p1", 100m, processorFee: 20m));
        await _ledger.Run(s => s.WinChargebackAsync("cb1", processorFeeReturned: 20m));

        Assert.Equal(1.75m, await LedgerBalance(Accounts.ProcessorFees));
        Assert.Equal(98.25m, await LedgerBalance(Accounts.Cash));
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Settle_job_settles_payments_whose_money_is_available()
    {
        var now = DateTimeOffset.UtcNow;
        await _ledger.Run(s => s.RecordCaptureAsync("due", M, 100m, settlesOn: now.AddMinutes(-1)));
        await _ledger.Run(s => s.RecordCaptureAsync("later", M, 100m, settlesOn: now.AddDays(2)));
        await _ledger.Run(s => s.RecordCaptureAsync("unknown", M, 100m));

        Assert.Equal(1, await _ledger.Run(s => s.SettleDuePaymentsAsync()));
        Assert.Equal(0, await _ledger.Run(s => s.SettleDuePaymentsAsync())); // nothing left

        Assert.True((await _ledger.Run(s => s.GetPaymentAsync("due"))).Settled);
        Assert.False((await _ledger.Run(s => s.GetPaymentAsync("later"))).Settled);
        Assert.Equal(96.80m, await Available());
    }

    [Fact]
    public async Task Settle_job_goes_on_past_a_payment_that_fails()
    {
        var now = DateTimeOffset.UtcNow;
        var broken = await _ledger.Run(s => s.RecordCaptureAsync("broken", M, 100m, settlesOn: now.AddMinutes(-2)));
        await _ledger.Run(s => s.RecordCaptureAsync("due", M, 100m, settlesOn: now.AddMinutes(-1)));
        // Its settlement is in the journal already with another amount, so settling it is refused.
        await _ledger.RunStore(store => store.InTransactionAsync(ct =>
        {
            store.Add(JournalEntry.Create(new EntryToPost(EntrySource.Settle(broken.Id), "Wrong",
                [Posting.Debit(Accounts.Cash, 1m), Posting.Credit(Accounts.FeeRevenue, 1m)]), now));
            return Task.FromResult(0);
        }, default));

        var error = await Assert.ThrowsAsync<AggregateException>(() => _ledger.Run(s => s.SettleDuePaymentsAsync()));

        Assert.Contains("Settling broken failed", Assert.Single(error.InnerExceptions).Message);
        Assert.True((await _ledger.Run(s => s.GetPaymentAsync("due"))).Settled);
    }

    [Fact]
    public async Task Payout_leaves_one_instruction_to_send_it()
    {
        await Sale("p1", 100m);

        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M)); // retry

        var sent = Assert.Single(await Outbox());
        Assert.Equal((PayoutInstructionKind.Send, "po1", M, 96.80m, OutboxStatus.Pending),
            (sent.Kind, sent.PayoutId, sent.MerchantId, sent.Amount, sent.Status));
    }

    [Fact]
    public async Task Daily_payout_run_pays_enabled_merchants_once_a_day()
    {
        await _ledger.Run(s => s.RegisterMerchantAsync("restricted", payoutsEnabled: false));
        await Sale("p1", 100m);
        await _ledger.Run(async s =>
        {
            await s.RecordCaptureAsync("p2", "restricted", 100m);
            await s.SettleAsync("p2");
        });
        var today = new DateOnly(2026, 12, 17);

        var payouts = await _ledger.Run(s => s.PayOutAllMerchantsAsync(today));
        await _ledger.Run(s => s.PayOutAllMerchantsAsync(today)); // run again the same day

        var payout = Assert.Single(payouts);
        Assert.Equal($"po_{M}_20261217", payout.ExternalId.Value);
        Assert.Single(await Outbox());
        Assert.Equal(0m, await Available());
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync("restricted")));
    }

    [Fact]
    public async Task Failed_payout_is_returned_only_after_the_money_is_taken_back()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));

        await _ledger.Run(s => s.ReportPayoutFailedAsync("po1"));
        await _ledger.Run(s => s.ReportPayoutFailedAsync("po1")); // the event again

        Assert.Equal(0m, await Available()); // not yet: the processor still holds it
        Assert.Single(await Outbox(), o => o.Kind == PayoutInstructionKind.Return);
        await _ledger.Run(s => s.FailPayoutAsync("po1")); // what the worker calls once it is back
        Assert.Equal(96.80m, await Available());
    }

    [Fact]
    public async Task Payout_returned_after_it_was_paid_goes_back_to_the_merchant()
    {
        await Sale("p1", 100m);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.ConfirmPayoutAsync("po1"));
        var cash = await LedgerBalance(Accounts.Cash);

        await _ledger.Run(s => s.ReportPayoutFailedAsync("po1")); // the bank sent it back days later
        Assert.Equal(0m, await Available()); // not yet: the processor still holds it
        Assert.Single(await Outbox(), o => o.Kind == PayoutInstructionKind.Return);
        await _ledger.Run(s => s.FailPayoutAsync("po1"));
        await _ledger.Run(s => s.FailPayoutAsync("po1")); // retry

        Assert.Equal(96.80m, await Available());
        Assert.Equal(cash + 96.80m, await LedgerBalance(Accounts.Cash));
        Assert.Equal(0m, await LedgerBalance(Accounts.PayoutsInTransit));
        Assert.Single(await _ledger.Run(s => s.GetJournalAsync()), e => e.OperationType == OperationType.PayoutReturned);
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Merchant_balances_are_read_for_every_merchant()
    {
        await _ledger.Run(s => s.RegisterMerchantAsync("m2", payoutsEnabled: false));
        await Sale("p1", 100m);
        await _ledger.Run(s => s.RecordCaptureAsync("p2", "m2", 50m));

        var balances = await _ledger.Run(s => s.GetMerchantBalancesAsync());

        Assert.Equal(
            [(M, 0m, 96.80m), ("m2", 48.25m, 0m)],
            balances.Select(b => (b.Merchant.ExternalId.Value, b.Pending, b.Available)));
    }

    [Fact]
    public async Task Payout_run_goes_on_past_a_merchant_whose_payout_fails()
    {
        var day = new DateOnly(2026, 12, 18);
        var m1 = await _ledger.Run(s => s.GetMerchantAsync(M));
        var m2 = await _ledger.Run(s => s.RegisterMerchantAsync("m2", payoutsEnabled: true));
        await _ledger.Run(async s => { await s.RecordCaptureAsync("p1", "m2", 100m); await s.SettleAsync("p1"); });
        // m1's payout id for the day is taken by a payout to m2, so the run's payout to m1 is refused.
        await _ledger.Run(s => s.CreatePayoutAsync(Payout.DailyId(m1, day).Value, "m2"));
        await _ledger.Run(async s => { await s.RecordCaptureAsync("p2", "m2", 50m); await s.SettleAsync("p2"); });

        var error = await Assert.ThrowsAsync<AggregateException>(() => _ledger.Run(s => s.PayOutAllMerchantsAsync(day)));

        Assert.Contains($"Payout to {M} failed", Assert.Single(error.InnerExceptions).Message);
        Assert.Equal(48.25m, (await _ledger.Run(s => s.GetPayoutAsync(Payout.DailyId(m2, day).Value))).Amount);
    }

    private Task<List<OutboxInstruction>> Outbox() =>
        _ledger.RunDb(db => db.OutboxInstructions.AsNoTracking().OrderBy(o => o.Id).ToListAsync());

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
