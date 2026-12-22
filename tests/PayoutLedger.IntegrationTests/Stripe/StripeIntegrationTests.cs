using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;
using PayoutLedger.Infrastructure.Persistence;
using PayoutLedger.Stripe;
using EventUtility = Stripe.EventUtility;

namespace PayoutLedger.IntegrationTests.Stripe;

/// <summary>
/// The Stripe integration against a fake Stripe (<see cref="FakeStripe"/>) and payloads shaped like
/// Stripe's, on a real SQL Server database: no Stripe account needed.
/// </summary>
public class StripeIntegrationTests : IAsyncLifetime
{
    private const string Secret = "whsec_test_secret";
    private const string M = "acct_m1";
    private readonly FakeStripe _stripe = new();
    private readonly ShiftedClock _clock = new();
    private readonly SqlServerLedger _ledger;
    private readonly StripeOptions _options = new()
    {
        WebhookSecret = Secret, ConnectWebhookSecret = Secret, Currency = "eur", StuckPayoutAge = TimeSpan.Zero,
    };

    public StripeIntegrationTests()
    {
        _ledger = new SqlServerLedger(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IStripeGateway>(_stripe);
            services.AddPayoutLedgerStripe(_options, runJobs: false);
        });
    }

    public async Task InitializeAsync()
    {
        await _ledger.InitializeAsync();
        _stripe.Accounts[M] = new AccountFacts(M, PayoutsEnabled: true);
        await _ledger.Run(s => s.RegisterMerchantAsync(M, payoutsEnabled: true));
    }

    public Task DisposeAsync() => _ledger.DisposeAsync();

    // Webhooks

    [Fact]
    public async Task Webhook_with_a_bad_signature_is_refused()
    {
        var payload = StripeEvents.PaymentSucceeded("pi_1", M, 10000);

        Assert.Equal(400, await Deliver(payload, signature: "t=1,v1=bad"));
        Assert.Equal(400, await Deliver(payload, secret: "whsec_other"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("t=1")]
    public async Task Webhook_without_a_usable_signature_is_refused(string? header) =>
        Assert.Equal(400, await Scoped<StripeWebhook, int>(w => w.ReceiveAsync("{}", header, Secret, default)));

    [Theory]
    [InlineData("100", 100d)]
    [InlineData("100.50", 100.5d)]
    [InlineData("100,00", null)]
    [InlineData("1,000.00", null)]
    [InlineData("-5", null)]
    public void Typed_amounts_with_a_comma_are_refused(string text, double? expected) =>
        Assert.Equal((decimal?)expected, StripeAmounts.TryParse(text, out var amount) ? amount : null);

    [Fact]
    public async Task Payment_posts_Stripes_fee_and_settles_when_its_money_is_available()
    {
        _stripe.Charges["pi_1"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow.AddMinutes(-1));
        var payload = StripeEvents.PaymentSucceeded("pi_1", M, 10000);

        Assert.Equal(200, await Deliver(payload));
        Assert.Equal(200, await Deliver(payload)); // Stripe delivers again

        var payment = await _ledger.Run(s => s.GetPaymentAsync("pi_1"));
        Assert.Equal((100m, 3.20m, 1.75m), (payment.Gross, payment.Fee, payment.ProcessorFee));
        Assert.Equal(98.25m, await LedgerBalance(Accounts.Cash));
        Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));

        Assert.Equal(1, await _ledger.Run(s => s.SettleDuePaymentsAsync()));
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
    }

    [Fact]
    public async Task Payment_whose_charge_Stripe_has_not_made_yet_is_retried_by_Stripe()
    {
        Assert.Equal(500, await Deliver(StripeEvents.PaymentSucceeded("pi_1", M, 10000)));
        Assert.Empty(await Issues());
    }

    [Fact]
    public async Task Payment_in_another_currency_is_refused_and_kept_as_an_issue()
    {
        _stripe.Charges["pi_1"] = new ChargeFacts(10000, "usd", 175, "usd", DateTimeOffset.UtcNow);

        Assert.Equal(200, await Deliver(StripeEvents.PaymentSucceeded("pi_1", M, 10000, currency: "usd")));

        var issue = Assert.Single(await Issues());
        Assert.Equal("payment_intent.succeeded", issue.Type);
        Assert.Contains("usd", issue.Reason);
        Assert.Empty(await _ledger.Run(s => s.GetJournalAsync()));
    }

    [Fact]
    public async Task Payment_for_a_merchant_registered_later_posts_when_reconciliation_retries_it()
    {
        _stripe.Charges["pi_1"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow);
        Assert.Equal(200, await Deliver(StripeEvents.PaymentSucceeded("pi_1", "acct_late", 10000)));
        Assert.Contains("unknown merchant", Assert.Single(await Issues()).Reason);

        _stripe.Accounts["acct_late"] = new AccountFacts("acct_late", PayoutsEnabled: true);
        await _ledger.Run(s => s.RegisterMerchantAsync("acct_late", payoutsEnabled: true));
        _stripe.Balance = new BalanceFacts(0, 9825);
        var report = await Reconcile();

        Assert.NotNull(Assert.Single(await Issues()).ResolvedAt);
        Assert.Equal(100m, (await _ledger.Run(s => s.GetPaymentAsync("pi_1"))).Gross);
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Dispute_follows_the_money_with_Stripes_fees()
    {
        await StripeSale("pi_1", 10000, fee: 175);

        // Before the payment exists the dispute must wait: Stripe retries.
        Assert.Equal(500, await Deliver(StripeEvents.Dispute("charge.dispute.funds_withdrawn", "dp_0", "pi_unknown", 10000, "needs_response", (-10000, 2000))));

        Assert.Equal(200, await Deliver(StripeEvents.Dispute("charge.dispute.created", "dp_1", "pi_1", 10000, "needs_response")));
        Assert.Empty(await _ledger.Run(s => s.GetJournalAsync()).ContinueWith(t => t.Result.Where(e => e.OperationType == OperationType.ChargebackOpened)));

        Assert.Equal(200, await Deliver(StripeEvents.Dispute("charge.dispute.funds_withdrawn", "dp_1", "pi_1", 10000, "needs_response", (-10000, 2000))));
        var chargeback = await _ledger.Run(s => s.GetChargebackAsync("dp_1"));
        Assert.Equal((100m, 15m, 20m), (chargeback.Amount, chargeback.Fee, chargeback.ProcessorFee));
        Assert.Equal(96.80m - 115m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));

        Assert.Equal(200, await Deliver(StripeEvents.Dispute("charge.dispute.funds_reinstated", "dp_1", "pi_1", 10000, "won", (-10000, 2000), (10000, -2000))));
        Assert.Equal(200, await Deliver(StripeEvents.Dispute("charge.dispute.closed", "dp_1", "pi_1", 10000, "won", (-10000, 2000), (10000, -2000))));
        chargeback = await _ledger.Run(s => s.GetChargebackAsync("dp_1"));
        Assert.Equal((ChargebackStatus.Won, 20m), (chargeback.Status, chargeback.ProcessorFeeReturned));
        Assert.Equal(1.75m, await LedgerBalance(Accounts.ProcessorFees)); // the dispute fee came back
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Lost_dispute_closes_the_chargeback()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await Deliver(StripeEvents.Dispute("charge.dispute.funds_withdrawn", "dp_1", "pi_1", 10000, "needs_response", (-10000, 2000)));

        Assert.Equal(200, await Deliver(StripeEvents.Dispute("charge.dispute.closed", "dp_1", "pi_1", 10000, "lost", (-10000, 2000))));

        Assert.Equal(ChargebackStatus.Lost, (await _ledger.Run(s => s.GetChargebackAsync("dp_1"))).Status);
    }

    [Fact]
    public async Task Refund_is_refused_and_kept_as_an_issue_that_reconciliation_reports()
    {
        Assert.Equal(200, await Deliver(StripeEvents.ChargeRefunded("ch_1")));

        Assert.Contains("refund", Assert.Single(await Issues()).Reason);
        var report = await Reconcile();
        Assert.Contains(report.Differences, d => d.Contains("charge.refunded"));
    }

    [Fact]
    public async Task Account_updated_asks_Stripe_for_the_account_rather_than_trust_the_payload()
    {
        await _ledger.Run(s => s.RegisterMerchantAsync("acct_new", payoutsEnabled: false));
        _stripe.Accounts["acct_new"] = new AccountFacts("acct_new", PayoutsEnabled: true);

        Assert.Equal(200, await Deliver(StripeEvents.AccountUpdated("acct_new"))); // payload says off

        Assert.True((await _ledger.Run(s => s.GetMerchantAsync("acct_new"))).PayoutsEnabled);

        // Onboarding created it at Stripe but has not registered it yet: Stripe retries.
        _stripe.Accounts["acct_not_registered_yet"] = new AccountFacts("acct_not_registered_yet", PayoutsEnabled: true);
        Assert.Equal(500, await Deliver(StripeEvents.AccountUpdated("acct_not_registered_yet")));
    }

    [Fact]
    public async Task Event_of_a_type_the_ledger_does_not_handle_is_ignored()
    {
        var payload = StripeEvents.ConnectedPayout("payout.paid", M, ledgerPayoutId: null); // made in Stripe's dashboard

        Assert.Equal(200, await Deliver(payload));
        Assert.Empty(await Issues());
    }

    [Fact]
    public async Task Event_whose_request_Stripe_refuses_is_kept_as_an_issue_and_does_not_stop_reconciliation()
    {
        _stripe.Accounts.Remove(M); // say the platform may no longer read the account

        Assert.Equal(200, await Deliver(StripeEvents.AccountUpdated(M)));
        Assert.Contains("Stripe refused", Assert.Single(await Issues()).Reason);

        _stripe.Events.Add((M, StripeEvents.Parse(StripeEvents.AccountUpdated(M)))); // and replayed
        var report = await Reconcile();

        Assert.Equal(2, (await Issues()).Count);
        Assert.Contains(report.Actions, a => a.StartsWith("compared cash"));
    }

    // Payouts through the outbox

    [Fact]
    public async Task Payout_is_transferred_and_paid_out_then_confirmed_by_Stripe()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        var payout = (await _ledger.Run(s => s.CreatePayoutAsync("po1", M)))!;

        await RunOutbox();
        await RunOutbox(); // nothing left: no second transfer

        Assert.Equal(1, _stripe.TransferCalls);
        Assert.Equal(9680, _stripe.Transfers["po1"].Amount);
        Assert.Equal(M, _stripe.ConnectedPayouts["po1"].Account);
        Assert.Equal(OutboxStatus.Done, Assert.Single(await Outbox()).Status);

        Assert.Equal(200, await Deliver(StripeEvents.ConnectedPayout("payout.paid", M, "po1")));
        Assert.Equal(PayoutStatus.Paid, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(98.25m - payout.Amount, await LedgerBalance(Accounts.Cash));
    }

    [Fact]
    public async Task Transfer_Stripe_refuses_fails_the_payout_and_returns_the_money()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailTransfers = new StripeRefusedException("Insufficient funds in Stripe account.");

        await RunOutbox();

        var instruction = Assert.Single(await Outbox());
        Assert.Equal(OutboxStatus.Failed, instruction.Status);
        Assert.Contains("Insufficient funds", instruction.LastError);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
    }

    [Fact]
    public async Task Payout_Stripe_refuses_after_the_transfer_takes_the_transfer_back()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailConnectedPayouts = new StripeRefusedException("The bank account is closed.");

        await RunOutbox();

        Assert.Equal(_stripe.Transfers["po1"].Amount, _stripe.Transfers["po1"].AmountReversed);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
    }

    [Fact]
    public async Task Temporary_Stripe_error_is_tried_again_later()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailTransfers = new HttpRequestException("Connection reset.");

        await RunOutbox();

        var instruction = Assert.Single(await Outbox());
        Assert.Equal((OutboxStatus.Pending, 1), (instruction.Status, instruction.Attempts));
        Assert.True(instruction.NextAttemptAt > DateTimeOffset.UtcNow);
        Assert.Equal(PayoutStatus.InTransit, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
    }

    [Fact]
    public async Task Stripe_timeout_is_tried_again_later_and_does_not_hold_up_the_queue()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailTransfers = new TaskCanceledException("HttpClient.Timeout elapsed."); // how HttpClient reports one

        await RunOutbox();

        var instruction = Assert.Single(await Outbox());
        Assert.Equal((OutboxStatus.Pending, 1), (instruction.Status, instruction.Attempts));
        Assert.True(instruction.NextAttemptAt > DateTimeOffset.UtcNow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the bank sent it back after Stripe called it paid: no longer in transit
    public async Task Return_Stripe_refuses_is_reported_and_tried_again_until_it_works(bool paidBefore)
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await RunOutbox();
        if (paidBefore)
            await Deliver(StripeEvents.ConnectedPayout("payout.paid", M, "po1"));
        _stripe.ConnectedPayouts["po1"] = (M, new ConnectedPayoutFacts("po_stripe_1", "failed"));
        await Deliver(StripeEvents.ConnectedPayout("payout.failed", M, "po1"));
        _stripe.FailReversals = new StripeRefusedException("The account's balance is too low.");
        await RunOutbox();

        for (var run = 0; run < 2; run++) // reported for as long as Stripe refuses
        {
            Assert.Contains((await Reconcile()).Differences, d => d.Contains("po1") && d.Contains("balance is too low"));
            await RunOutbox();
        }

        _stripe.FailReversals = null;
        await Reconcile();
        await RunOutbox();

        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        var report = await Reconcile();
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Payout_failed_at_the_bank_is_reversed_then_returned_to_the_merchant()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await RunOutbox();

        Assert.Equal(200, await Deliver(StripeEvents.ConnectedPayout("payout.failed", M, "po1")));
        Assert.Equal(PayoutStatus.InTransit, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status); // not before the money is back

        await RunOutbox();

        Assert.Equal(_stripe.Transfers["po1"].Amount, _stripe.Transfers["po1"].AmountReversed);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
    }

    [Fact]
    public async Task Payout_the_bank_returns_after_Stripe_said_paid_goes_back_to_the_merchant()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await RunOutbox();

        Assert.Equal(200, await Deliver(StripeEvents.ConnectedPayout("payout.paid", M, "po1")));
        Assert.Equal(200, await Deliver(StripeEvents.ConnectedPayout("payout.failed", M, "po1"))); // days later
        await RunOutbox();

        Assert.Equal(_stripe.Transfers["po1"].Amount, _stripe.Transfers["po1"].AmountReversed);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        Assert.Equal(98.25m, await LedgerBalance(Accounts.Cash));
        Assert.Empty(await Issues());
        var report = await Reconcile();
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Payout_events_out_of_order_still_end_with_the_payout_returned()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await RunOutbox();
        var paid = StripeEvents.ConnectedPayout("payout.paid", M, "po1");

        Assert.Equal(200, await Deliver(StripeEvents.ConnectedPayout("payout.failed", M, "po1")));
        Assert.Equal(200, await Deliver(paid)); // sent first, delivered last
        await RunOutbox();
        Assert.Equal(200, await Deliver(paid)); // delivered again once the payout is returned: old news

        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        Assert.Equal(98.25m, await LedgerBalance(Accounts.Cash));
        Assert.Empty(await Issues());
        Assert.True(await _ledger.Run(s => s.IsLedgerInBalanceAsync()));
    }

    [Fact]
    public async Task Payout_the_ledger_failed_already_is_not_sent()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await _ledger.Run(s => s.FailPayoutAsync("po1")); // as if the runner stopped after failing it, before saving its row

        await RunOutbox();

        Assert.Equal(0, _stripe.TransferCalls);
        var instruction = Assert.Single(await Outbox());
        Assert.Equal(OutboxStatus.Failed, instruction.Status);
        Assert.Contains("Failed in the ledger", instruction.LastError);
    }

    [Fact]
    public async Task Payout_refused_whose_transfer_cannot_be_taken_back_stays_in_transit_and_is_reported()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailConnectedPayouts = new StripeRefusedException("The bank account is closed.");
        _stripe.FailReversals = new StripeRefusedException("The account's balance is too low.");

        await RunOutbox();

        var instruction = Assert.Single(await Outbox());
        Assert.Equal(OutboxStatus.Failed, instruction.Status);
        Assert.Contains("taking the transfer back refused too", instruction.LastError);
        Assert.Equal(PayoutStatus.InTransit, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status); // not paid out again
        Assert.Equal(0m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));

        var report = await Reconcile();
        Assert.Contains(report.Differences, d => d.Contains("transferred to acct_m1 but not paid out"));
        Assert.DoesNotContain(report.Differences, d => d.StartsWith("Stripe's balance")); // the cash is explained
    }

    [Fact]
    public async Task Payout_and_reversal_refused_are_tried_again_until_the_payout_goes_through()
    {
        _options.StuckPayoutAge = TimeSpan.FromDays(3); // reported at once all the same
        await RefusedPayoutLeftOnTheMerchantsAccount();

        var report = await Reconcile(); // Stripe still refuses
        await RunOutbox();
        Assert.Contains(report.Differences, d => d.Contains("po1") && d.Contains("still in transit") && d.Contains("bank account is closed"));

        _stripe.FailConnectedPayouts = _stripe.FailReversals = null; // the merchant has a new bank account
        await Reconcile();
        await RunOutbox();

        Assert.Equal(["po1"], _stripe.PayoutsMade);
        Assert.Equal(["po1"], _stripe.TransfersMade);
        Assert.Equal(OutboxStatus.Done, Assert.Single(await Outbox()).Status);
        Assert.True((report = await Reconcile()).IsClean, report.ToString());
    }

    [Theory]
    [InlineData(0)] // reconciliation finds the stuck payout
    [InlineData(3)] // too young for that: the runner finds the transfer reversed when it tries again
    public async Task Refused_payout_whose_transfer_a_person_takes_back_returns_to_the_merchant(int stuckAfterDays)
    {
        _options.StuckPayoutAge = TimeSpan.FromDays(stuckAfterDays);
        await RefusedPayoutLeftOnTheMerchantsAccount();
        _stripe.FailConnectedPayouts = null; // Stripe would even make it now, out of money that is not there

        _stripe.TakeBack("po1"); // in Stripe's dashboard
        await Reconcile();
        Assert.Equal(stuckAfterDays == 0 ? PayoutStatus.Failed : PayoutStatus.InTransit, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        await RunOutbox();

        Assert.Empty(_stripe.PayoutsMade);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M)));
        var report = await Reconcile();
        Assert.True(report.IsClean, report.ToString());
    }

    [Theory]
    [InlineData("acct_other", 9680)]
    [InlineData(M, 5000)]
    public async Task Transfer_of_another_payout_under_the_same_id_is_neither_used_nor_taken_back(string destination, long amount)
    {
        // Left at Stripe by a ledger whose database was dropped.
        _stripe.Transfers["po1"] = new TransferFacts("tr_old", destination, amount, 0);
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailConnectedPayouts = new StripeRefusedException("You have insufficient funds in your Stripe account.");

        await RunOutbox();

        Assert.Equal(0, _stripe.Transfers["po1"].AmountReversed);
        Assert.Contains("tr_old", Assert.Single(await Outbox()).LastError);
        Assert.Equal(PayoutStatus.Failed, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.Equal(96.80m, await _ledger.Run(s => s.GetAvailableBalanceAsync(M))); // for the next day's payout
    }

    [Fact]
    public async Task Transfer_made_before_Stripe_forgot_its_key_is_not_made_again()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.LoseTransferResponses = new HttpRequestException("The response timed out."); // Stripe made it all the same
        await RunOutbox();
        _stripe.LoseTransferResponses = null;
        await GiveUpOutbox();
        _stripe.ForgetIdempotencyKeys(); // a day later, reconciliation requeues it

        await Reconcile();
        await RunOutbox();

        Assert.Equal(["po1"], _stripe.TransfersMade);
        Assert.Equal(["po1"], _stripe.PayoutsMade);
        Assert.Equal(OutboxStatus.Done, Assert.Single(await Outbox()).Status);
    }

    [Fact]
    public async Task Payout_made_before_Stripe_forgot_its_key_is_not_made_again()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.LoseConnectedPayoutResponses = new HttpRequestException("The response timed out."); // Stripe made it all the same
        await RunOutbox();
        _stripe.LoseConnectedPayoutResponses = null;
        await GiveUpOutbox();
        _stripe.ForgetIdempotencyKeys(); // a day later, reconciliation requeues it

        await Reconcile();
        await RunOutbox();

        Assert.Equal(["po1"], _stripe.TransfersMade);
        Assert.Equal(["po1"], _stripe.PayoutsMade);
        Assert.Equal(OutboxStatus.Done, Assert.Single(await Outbox()).Status);
    }

    // Reconciliation

    [Fact]
    public async Task Reconciliation_replays_events_the_webhooks_missed()
    {
        _stripe.Charges["pi_missed"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow);
        _stripe.Events.Add((null, StripeEvents.Parse(StripeEvents.PaymentSucceeded("pi_missed", M, 10000))));
        _stripe.Balance = new BalanceFacts(0, 9825);

        var report = await Reconcile();
        var again = await Reconcile(); // from the cursor, a few minutes back: the event again, a no-op

        Assert.Equal(100m, (await _ledger.Run(s => s.GetPaymentAsync("pi_missed"))).Gross);
        Assert.Single(await _ledger.Run(s => s.GetJournalAsync()));
        Assert.True(report.IsClean, report.ToString());
        Assert.True(again.IsClean, again.ToString());
        Assert.NotNull(await _ledger.RunDb(db => db.StripeEventCursors.SingleAsync(c => c.Account == StripeReconciler.PlatformAccount)
            .ContinueWith(t => t.Result.ReadUpTo)));
    }

    [Fact]
    public async Task Replay_keeps_an_event_that_waits_too_long_as_an_issue_and_goes_on()
    {
        _stripe.Events.Add((null, StripeEvents.Parse(StripeEvents.Dispute(
            "charge.dispute.funds_withdrawn", "dp_1", "pi_late", 10000, "needs_response", (-10000, 2000)))));
        _stripe.Charges["pi_missed"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow);
        _stripe.Events.Add((null, StripeEvents.Parse(StripeEvents.PaymentSucceeded("pi_missed", M, 10000))));
        _stripe.Balance = new BalanceFacts(0, 9825);

        var report = await Reconcile();

        Assert.Equal(100m, (await _ledger.Run(s => s.GetPaymentAsync("pi_missed"))).Gross); // the event after it ran
        Assert.StartsWith("Waits", Assert.Single(await Issues()).Reason);
        Assert.Contains(report.Differences, d => d.Contains("(charge.dispute.funds_withdrawn) still waits"));

        // Its payment arrives: the next run posts the dispute.
        await StripeSale("pi_late", 10000, fee: 175);
        _stripe.Balance = _stripe.Balance with { Available = _stripe.Balance.Available - 12000 }; // amount and Stripe's fee
        report = await Reconcile();

        Assert.NotNull(Assert.Single(await Issues()).ResolvedAt);
        Assert.Equal(100m, (await _ledger.Run(s => s.GetChargebackAsync("dp_1"))).Amount);
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Event_refused_for_another_reason_than_before_is_reported_with_the_new_one()
    {
        _stripe.Charges["pi_1"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow);
        await Deliver(StripeEvents.PaymentSucceeded("pi_1", "acct_late", 10000)); // refused: unknown merchant
        await _ledger.Run(s => s.RegisterMerchantAsync("acct_late", payoutsEnabled: false));
        _stripe.Charges["pi_1"] = _stripe.Charges["pi_1"] with { FeeCurrency = "usd" };

        var report = await Reconcile();

        Assert.Contains("is in usd", Assert.Single(report.Differences, d => d.Contains("still refused")));
    }

    [Fact]
    public async Task Cash_difference_is_gone_once_a_person_posts_its_cause()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        _stripe.Balance = new BalanceFacts(9625, 0); // Stripe took its monthly fee
        Assert.Contains("-2", Assert.Single((await Reconcile()).Differences));

        await _ledger.Run(s => s.RecordAdjustmentAsync("adj_1", "platform:processor_fees", "platform:cash", 2m, "Stripe's monthly fee"));

        var report = await Reconcile();
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Reconciliation_goes_on_when_one_account_cannot_be_read()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        _stripe.FailEventListing[M] = new HttpRequestException("Connection reset.");

        var report = await Reconcile();

        Assert.Contains($"Replay of {M} failed: Connection reset.", report.Differences);
        Assert.Contains(report.Actions, a => a.StartsWith("compared cash"));
        Assert.Single(report.Differences);
    }

    [Fact]
    public async Task Reconciliation_goes_on_when_Stripe_times_out()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        _stripe.FailEventListing[M] = new TaskCanceledException("HttpClient.Timeout elapsed.");

        var report = await Reconcile();

        Assert.Contains($"Replay of {M} failed", Assert.Single(report.Differences));
        Assert.Contains(report.Actions, a => a.StartsWith("compared cash"));
    }

    [Fact]
    public async Task Events_missed_in_a_long_outage_are_replayed_though_none_came_before_it()
    {
        await Reconcile(); // no events yet
        _stripe.Charges["pi_missed"] = new ChargeFacts(10000, "eur", 175, "eur", DateTimeOffset.UtcNow);
        _stripe.Events.Add((null, StripeEvents.Parse(StripeEvents.PaymentSucceeded("pi_missed", M, 10000))));
        _stripe.Balance = new BalanceFacts(0, 9825);
        _clock.Offset = TimeSpan.FromDays(3); // longer than FirstReplayWindow

        var report = await Reconcile();

        Assert.Equal(100m, (await _ledger.Run(s => s.GetPaymentAsync("pi_missed"))).Gross);
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Reconciliation_reports_a_balance_that_is_not_the_sum_of_its_postings()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.RunDb(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE AccountBalances SET Balance = Balance - 7 WHERE Account LIKE 'merchant:%:available'"));

        var report = await Reconcile();

        Assert.Contains(":available", Assert.Single(report.Differences));
    }

    [Fact]
    public async Task Cash_compare_counts_a_transfer_whose_payout_is_still_being_retried()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailConnectedPayouts = new HttpRequestException("Connection reset."); // the transfer went through
        await RunOutbox();
        Assert.Equal(OutboxStatus.Pending, Assert.Single(await Outbox()).Status);

        var report = await Reconcile();

        Assert.DoesNotContain(report.Differences, d => d.StartsWith("Stripe's balance"));
    }

    [Fact]
    public async Task Reconciliation_confirms_a_stuck_payout_Stripe_paid()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await RunOutbox();
        _stripe.ConnectedPayouts["po1"] = (M, new ConnectedPayoutFacts("po_stripe_1", "paid")); // its payout.paid never arrived

        var report = await Reconcile();

        Assert.Contains(report.Actions, a => a.Contains("confirmed payout po1"));
        Assert.Equal(PayoutStatus.Paid, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
        Assert.True(report.IsClean, report.ToString());
    }

    [Fact]
    public async Task Reconciliation_requeues_an_instruction_that_gave_up()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        await GiveUpOutbox();

        var report = await Reconcile();
        await RunOutbox();

        Assert.Contains(report.Actions, a => a.Contains("requeued Send of payout po1"));
        Assert.Equal(OutboxStatus.Done, Assert.Single(await Outbox()).Status);
    }

    [Fact]
    public async Task Reconciliation_reports_cash_it_cannot_explain_and_posts_nothing()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        _stripe.Balance = new BalanceFacts(0, 9000); // 8.25 missing at Stripe
        var entries = (await _ledger.Run(s => s.GetJournalAsync())).Count;

        var report = await Reconcile();

        Assert.Contains(report.Differences, d => d.Contains("-8.25") || d.Contains("-8,25"));
        Assert.Equal(entries, (await _ledger.Run(s => s.GetJournalAsync())).Count);
    }

    [Fact]
    public async Task Onboarding_registers_the_account_with_payouts_off_until_Stripe_enables_them()
    {
        var merchant = await Scoped<StripeCommands, PayoutLedger.Domain.Merchant>(c => c.OnboardTestMerchantAsync(default));

        Assert.False(merchant.PayoutsEnabled);
        Assert.StartsWith("acct_", merchant.ExternalId.Value);
    }

    // Helpers

    /// <summary>The real time, moved on by <see cref="Offset"/>.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    /// <summary>A payout, po1, that Stripe refused after its transfer, and whose transfer it refused to take back.</summary>
    private async Task RefusedPayoutLeftOnTheMerchantsAccount()
    {
        await StripeSale("pi_1", 10000, fee: 175);
        await _ledger.Run(s => s.CreatePayoutAsync("po1", M));
        _stripe.FailConnectedPayouts = new StripeRefusedException("The bank account is closed.");
        _stripe.FailReversals = new StripeRefusedException("The account's balance is too low.");
        await RunOutbox();
        Assert.Equal(PayoutStatus.InTransit, (await _ledger.Run(s => s.GetPayoutAsync("po1"))).Status);
    }

    /// <summary>A Stripe payment delivered by webhook and settled; Stripe's balance holds what the platform kept.</summary>
    private async Task StripeSale(string paymentIntentId, long amount, long fee)
    {
        _stripe.Charges[paymentIntentId] = new ChargeFacts(amount, "eur", fee, "eur", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(200, await Deliver(StripeEvents.PaymentSucceeded(paymentIntentId, M, amount)));
        await _ledger.Run(s => s.SettleAsync(paymentIntentId));
        _stripe.Balance = _stripe.Balance with { Available = _stripe.Balance.Available + amount - fee };
    }

    private Task<int> Deliver(string payload, string? signature = null, string secret = Secret) =>
        Scoped<StripeWebhook, int>(w => w.ReceiveAsync(
            payload, signature ?? EventUtility.GenerateSignatureHeader(payload, secret, null), Secret, default));

    private Task RunOutbox() => Scoped<PayoutInstructionRunner, int>(r => r.RunDueAsync(default));

    /// <summary>The outbox's instruction fails until the runner gives up on it, as after hours of Stripe errors.</summary>
    private Task GiveUpOutbox() => _ledger.RunDb(async db =>
    {
        var instruction = await db.OutboxInstructions.SingleAsync();
        while (instruction.Status != OutboxStatus.GaveUp)
            instruction.RetryLater("Connection reset.", DateTimeOffset.UtcNow, PayoutInstructionRunner.MaxAttempts);
        return await db.SaveChangesAsync();
    });

    private Task<ReconciliationReport> Reconcile() => Scoped<StripeReconciler, ReconciliationReport>(r => r.RunAsync(default));

    private Task<decimal> LedgerBalance(Account account) => _ledger.Run(s => s.GetLedgerBalanceAsync(account));

    private Task<List<OutboxInstruction>> Outbox() =>
        _ledger.RunDb(db => db.OutboxInstructions.AsNoTracking().OrderBy(o => o.Id).ToListAsync());

    private Task<List<StripeEventIssue>> Issues() =>
        _ledger.RunDb(db => db.StripeEventIssues.AsNoTracking().OrderBy(i => i.Id).ToListAsync());

    private async Task<TResult> Scoped<TService, TResult>(Func<TService, Task<TResult>> use) where TService : notnull
    {
        await using var scope = _ledger.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
