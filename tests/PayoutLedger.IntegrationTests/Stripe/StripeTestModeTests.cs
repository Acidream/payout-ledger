using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Payments;
using PayoutLedger.Stripe;
using Xunit.Abstractions;

namespace PayoutLedger.IntegrationTests.Stripe;

/// <summary>Runs only when STRIPE_TEST_SECRET_KEY is set, so <c>dotnet test</c> works offline.</summary>
public sealed class StripeTestModeFactAttribute : FactAttribute
{
    public const string KeyVariable = "STRIPE_TEST_SECRET_KEY";

    public StripeTestModeFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(KeyVariable)))
            Skip = $"Set {KeyVariable} (sk_test_…) to run against Stripe test mode.";
    }
}

/// <summary>
/// The whole flow against Stripe's real test mode. Without a public webhook endpoint, events are
/// pulled the way reconciliation catches up on missed webhooks: by replaying them from Stripe.
/// Optional: STRIPE_TEST_CURRENCY (default eur) and STRIPE_TEST_COUNTRY (default DE) must match the
/// platform account's country.
/// </summary>
public class StripeTestModeTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);
    private SqlServerLedger? _ledger;

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable(StripeTestModeFactAttribute.KeyVariable) is not { Length: > 0 } key)
            return;
        var options = new StripeOptions
        {
            SecretKey = key,
            Currency = Environment.GetEnvironmentVariable("STRIPE_TEST_CURRENCY") ?? "eur",
            MerchantCountry = Environment.GetEnvironmentVariable("STRIPE_TEST_COUNTRY") ?? "DE",
            FirstReplayWindow = TimeSpan.FromMinutes(10),
        };
        options.Validate(webhooks: false);
        _ledger = new SqlServerLedger(services => services.AddPayoutLedgerStripe(options, runJobs: false));
        await _ledger.InitializeAsync();
    }

    public Task DisposeAsync() => _ledger?.DisposeAsync() ?? Task.CompletedTask;

    [StripeTestModeFact]
    public async Task Onboard_pay_settle_pay_out_and_dispute()
    {
        var ledger = _ledger!;

        var merchant = await Scoped<StripeCommands, Merchant>(c => c.OnboardTestMerchantAsync(default));
        var acct = merchant.ExternalId.Value;
        output.WriteLine($"merchant {acct}");
        await Eventually("payouts enabled by account.updated", async () =>
            (await ledger.Run(s => s.GetMerchantAsync(acct))).PayoutsEnabled);

        var paymentId = await Scoped<StripeCommands, string>(c => c.TakeTestPaymentAsync(acct, 100m, default));
        await Eventually("payment captured from payment_intent.succeeded", () => Exists(s => s.GetPaymentAsync(paymentId)));
        var payment = await ledger.Run(s => s.GetPaymentAsync(paymentId));
        Assert.True(payment.ProcessorFee > 0, "Stripe's fee is posted");

        await ledger.Run(s => s.SettleDuePaymentsAsync());
        Assert.True((await ledger.Run(s => s.GetPaymentAsync(paymentId))).Settled, "bypassPending money is available at once");

        var payout = await ledger.Run(s => s.CreatePayoutAsync($"po_e2e_{Guid.NewGuid():N}", acct));
        Assert.NotNull(payout);
        await Scoped<PayoutInstructionRunner, int>(r => r.RunDueAsync(default));
        var stripe = ledger.Services.GetRequiredService<IStripeGateway>();
        Assert.NotNull(await stripe.FindTransferAsync(payout.ExternalId.Value, default));
        Assert.NotNull(await stripe.FindConnectedPayoutAsync(acct, payout.ExternalId.Value, payout.CreatedAt, default));

        var disputedId = await Scoped<StripeCommands, string>(c => c.TakeTestPaymentAsync(acct, 50m, default, "pm_card_createDispute"));
        await Eventually("chargeback opened from charge.dispute.funds_withdrawn", () => Exists(async s =>
            (await s.GetJournalAsync()).Single(e => e.OperationType == Domain.Ledger.OperationType.ChargebackOpened)));
        Assert.Equal(PayoutStatus.InTransit, (await ledger.Run(s => s.GetPayoutAsync(payout.ExternalId.Value))).Status);

        var report = await Reconcile();
        output.WriteLine(report.ToString()); // a reused test account has other money in it: shown, not asserted
        Assert.True(await ledger.Run(s => s.IsLedgerInBalanceAsync()));
        _ = disputedId;
    }

    private async Task Eventually(string what, Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            await Reconcile();
            if (await condition())
                return;
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Gave up waiting for: {what}");
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task<bool> Exists<T>(Func<PaymentsService, Task<T>> find)
    {
        try
        {
            await _ledger!.Run(find);
            return true;
        }
        catch (Exception ex) when (ex is NotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private Task<ReconciliationReport> Reconcile() => Scoped<StripeReconciler, ReconciliationReport>(r => r.RunAsync(default));

    private async Task<TResult> Scoped<TService, TResult>(Func<TService, Task<TResult>> use) where TService : notnull
    {
        await using var scope = _ledger!.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
