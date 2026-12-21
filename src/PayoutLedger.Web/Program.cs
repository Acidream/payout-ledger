using System.Net;
using PayoutLedger.Application;
using PayoutLedger.Infrastructure;
using PayoutLedger.Stripe;

// Two ways to run it:
//   dotnet run --project src/PayoutLedger.Web                    the web host: webhooks, endpoints, jobs
//   dotnet run --project src/PayoutLedger.Web -- <command> ...   one command, then exit (see Commands below)
var command = args.FirstOrDefault() is { } first && Commands.Names.Contains(first) ? first : null;

// Settings for the host look like --urls=..., /urls ... or urls=...; any other word is a mistyped command.
if (command is null && args.FirstOrDefault() is { } word && !word.StartsWith('-') && !word.StartsWith('/') && !word.Contains('='))
    return Commands.ShowUsage();

// Settings: appsettings.json, then user-secrets (development), then environment variables, e.g. Stripe__SecretKey.
var builder = WebApplication.CreateBuilder(command is null ? args : []);
var options = builder.Configuration.GetSection("Stripe").Get<StripeOptions>() ?? new StripeOptions();
options.Validate(webhooks: command is null); // refuses live keys
var connectionString = builder.Configuration.GetConnectionString("PayoutLedger")
    ?? Environment.GetEnvironmentVariable("PAYOUT_LEDGER_DB")
    ?? PayoutLedger.Infrastructure.DependencyInjection.LocalDbConnectionString.Replace("Database=PayoutLedger;", "Database=PayoutLedgerStripe;");

builder.Services
    .AddPayoutLedgerApplication()
    .AddPayoutLedgerInfrastructure(connectionString)
    .AddPayoutLedgerStripe(options, runJobs: command is null);

var app = builder.Build();
await app.Services.EnsurePayoutLedgerDatabaseAsync();

if (command is not null)
    return await Commands.RunAsync(app.Services, args);

app.MapPost("/stripe/webhooks", (HttpRequest request, StripeWebhook webhook, CancellationToken ct) =>
    ReceiveAsync(request, webhook, options.WebhookSecret, ct));
app.MapPost("/stripe/connect-webhooks", (HttpRequest request, StripeWebhook webhook, CancellationToken ct) =>
    ReceiveAsync(request, webhook, options.ConnectWebhookSecret, ct));

// The webhooks above are open to anyone, as Stripe must reach them: their signature is the check.
// The rest shows balances and moves money, and this sample has no sign-in: it answers this machine only.
// Behind a reverse proxy every request comes from the proxy, so a real host needs authentication here.
var local = app.MapGroup("").AddEndpointFilter(async (context, next) =>
    context.HttpContext.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address)
        ? await next(context)
        : Results.StatusCode(StatusCodes.Status403Forbidden));

local.MapGet("/merchants", async (PaymentsService payments, CancellationToken ct) =>
    (await payments.GetMerchantBalancesAsync(ct)).Select(b => new
    {
        id = b.Merchant.ExternalId.Value,
        b.Merchant.PayoutsEnabled,
        pending = b.Pending,
        available = b.Available,
    }));

// The manual payout: the daily job does the same for every merchant.
local.MapPost("/merchants/{merchantId}/payouts", async (string merchantId, PaymentsService payments, CancellationToken ct) =>
    await payments.CreatePayoutAsync($"po_manual_{Guid.NewGuid():N}", merchantId, ct) is { } payout
        ? Results.Created($"/payouts/{payout.ExternalId}", new { id = payout.ExternalId.Value, payout.Amount, status = payout.Status.ToString() })
        : Results.Ok(new { message = "Nothing to pay out: payouts disabled, or the balance is below the minimum." }));

local.MapPost("/reconcile", async (StripeReconciler reconciler, CancellationToken ct) =>
{
    var report = await reconciler.RunAsync(ct);
    return Results.Ok(new { report.IsClean, report.Actions, report.Differences });
});

await app.RunAsync();
return 0;

static async Task<IResult> ReceiveAsync(HttpRequest request, StripeWebhook webhook, string secret, CancellationToken ct)
{
    using var reader = new StreamReader(request.Body);
    var payload = await reader.ReadToEndAsync(ct);
    return Results.StatusCode(await webhook.ReceiveAsync(payload, request.Headers["Stripe-Signature"], secret, ct));
}

/// <summary>The commands of the test-mode sample, each run once in a scope of its own.</summary>
internal static class Commands
{
    public static readonly HashSet<string> Names = ["onboard", "pay", "payout", "settle", "outbox", "reconcile", "merchants"];

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var payments = provider.GetRequiredService<PaymentsService>();
        switch (args)
        {
            case ["onboard"]:
                var merchant = await provider.GetRequiredService<StripeCommands>().OnboardTestMerchantAsync(default);
                Console.WriteLine($"Merchant {merchant.ExternalId} registered, payouts {(merchant.PayoutsEnabled ? "enabled" : "not enabled yet: account.updated will enable them")}.");
                return 0;

            case ["pay", var merchantId, var amountText, .. var card]:
                if (!StripeAmounts.TryParse(amountText, out var amount))
                {
                    Console.Error.WriteLine($"'{amountText}' is not an amount: write it like 100.00, without commas.");
                    return 2;
                }
                var paymentId = await provider.GetRequiredService<StripeCommands>()
                    .TakeTestPaymentAsync(merchantId, amount, default,
                        card is [var paymentMethod] ? paymentMethod : "pm_card_bypassPending");
                Console.WriteLine($"PaymentIntent {paymentId} confirmed; the ledger records it when payment_intent.succeeded arrives.");
                return 0;

            case ["payout", var merchantId]:
                var payout = await payments.CreatePayoutAsync($"po_manual_{Guid.NewGuid():N}", merchantId);
                Console.WriteLine(payout is null
                    ? "Nothing to pay out: payouts disabled, or the balance is below the minimum."
                    : $"Payout {payout.ExternalId} of {payout.Amount:0.00} in transit; the outbox job sends it.");
                return 0;

            case ["settle"]:
                Console.WriteLine($"Settled {await payments.SettleDuePaymentsAsync()} payment(s).");
                return 0;

            case ["outbox"]:
                Console.WriteLine($"Ran {await provider.GetRequiredService<PayoutInstructionRunner>().RunDueAsync(default)} instruction(s).");
                return 0;

            case ["reconcile"]:
                var report = await provider.GetRequiredService<StripeReconciler>().RunAsync(default);
                Console.WriteLine(report);
                return report.IsClean ? 0 : 1;

            case ["merchants"]:
                foreach (var (m, pending, available) in await payments.GetMerchantBalancesAsync())
                    Console.WriteLine($"{m.ExternalId}  payouts {(m.PayoutsEnabled ? "on " : "off")}  pending {pending:0.00}  available {available:0.00}");
                return 0;

            default:
                return ShowUsage();
        }
    }

    public static int ShowUsage()
    {
        Console.Error.WriteLine("Usage: onboard | pay <acct_…> <amount> [pm_card_…] | payout <acct_…> | settle | outbox | reconcile | merchants");
        return 2;
    }
}
