using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Infrastructure;

const string Merchant = "acme";
// LocalDB by default; set PAYOUT_LEDGER_DEMO_DB to use another SQL Server. Not the web host's
// PAYOUT_LEDGER_DB: the demo drops its database, and must never drop the one the host keeps its ledger in.
var connectionString = Environment.GetEnvironmentVariable("PAYOUT_LEDGER_DEMO_DB")
    ?? PayoutLedger.Infrastructure.DependencyInjection.LocalDbConnectionString;

// Composition root: the only place that knows all the layers.
await using var services = new ServiceCollection()
    .AddPayoutLedgerApplication()
    .AddPayoutLedgerInfrastructure(connectionString)
    .BuildServiceProvider();
await services.DeletePayoutLedgerDatabaseAsync(); // start every run from an empty ledger
await services.EnsurePayoutLedgerDatabaseAsync();

// A scope per step, like a web request or a webhook delivery would get.
async Task Run(Func<PaymentsService, Task> step)
{
    await using var scope = services.CreateAsyncScope();
    await step(scope.ServiceProvider.GetRequiredService<PaymentsService>());
}

Step("0. The merchant is registered (no payment processor here: payouts are enabled at once)");
await Run(book => book.RegisterMerchantAsync(Merchant, payoutsEnabled: true));

Step("1. Two sales are captured (one webhook arrives twice)");
await Run(async book =>
{
    await book.RecordCaptureAsync("pay_1", Merchant, 100.00m);
    await book.RecordCaptureAsync("pay_2", Merchant, 250.00m);
});
await Run(book => book.RecordCaptureAsync("pay_1", Merchant, 100.00m)); // retry: no second entry
await ShowMerchant();

Step("2. Both settle; the available balance is paid out");
await Run(async book =>
{
    await book.SettleAsync("pay_1");
    await book.SettleAsync("pay_2");
    var payout = await book.CreatePayoutAsync("po_1", Merchant);
    await book.ConfirmPayoutAsync(payout!.ExternalId.Value);
    Console.WriteLine($"   paid out {payout.Amount:0.00}");
});
await ShowMerchant();

Step("3. A chargeback on pay_2 arrives after the money left: the balance goes negative");
await Run(book => book.OpenChargebackAsync("cb_1", "pay_2", 250.00m));
await ShowMerchant();
await Run(async book => Console.WriteLine(
    $"   payout possible? {(await book.CreatePayoutAsync("po_2", Merchant) is null ? "no, balance below minimum" : "yes")}"));

Step("4. A new sale pays the debt back first");
await Run(async book =>
{
    await book.RecordCaptureAsync("pay_3", Merchant, 400.00m);
    await book.SettleAsync("pay_3");
});
await ShowMerchant();

Step("5. The merchant wins the dispute: 250.00 comes back, the 15.00 fee does not");
await Run(book => book.WinChargebackAsync("cb_1"));
await ShowMerchant();

Step("6. A payout bounces and is sent again");
await Run(async book =>
{
    var bounced = await book.CreatePayoutAsync("po_2", Merchant);
    await book.FailPayoutAsync(bounced!.ExternalId.Value);
    var resent = await book.CreatePayoutAsync("po_3", Merchant);
    await book.ConfirmPayoutAsync(resent!.ExternalId.Value);
    Console.WriteLine($"   po_2 {bounced.Amount:0.00} -> {(await book.GetPayoutAsync("po_2")).Status}");
    Console.WriteLine($"   po_3 {resent.Amount:0.00} -> {(await book.GetPayoutAsync("po_3")).Status}");
});
await ShowMerchant();

await Run(async book =>
{
    Step("Journal (read back from SQL Server)");
    foreach (var entry in await book.GetJournalAsync())
    {
        Console.WriteLine($"   #{entry.Sequence,-2} {entry.Description}");
        foreach (var p in entry.Postings.OrderBy(p => p.Line))
            Console.WriteLine($"         {(p.Amount > 0 ? "Dr" : "   Cr"),-5} {p.Account.Code,-30} {Math.Abs(p.Amount),10:0.00}");
    }

    Step("Balances (debits minus credits)");
    foreach (var balance in await book.GetBalancesAsync())
        Console.WriteLine($"   {balance.Account.Code,-30} {balance.Balance,10:0.00}");
    Console.WriteLine($"\n   All balances sum to zero: {await book.IsLedgerInBalanceAsync()}");
});
Console.WriteLine($"   Database: {connectionString}");

static void Step(string title) => Console.WriteLine($"\n{title}");

Task ShowMerchant() => Run(async book => Console.WriteLine(
    $"   {Merchant}: pending {await book.GetPendingBalanceAsync(Merchant):0.00}, available {await book.GetAvailableBalanceAsync(Merchant):0.00}"));
