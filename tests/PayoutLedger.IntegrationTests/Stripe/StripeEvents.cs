using System.Text.Json;
using System.Text.Json.Nodes;
using Stripe;

namespace PayoutLedger.IntegrationTests.Stripe;

/// <summary>
/// Webhook payloads shaped like Stripe's, with only the fields the integration reads. Each call
/// makes a new event id, created one second after the last, as Stripe would send them.
/// </summary>
internal static class StripeEvents
{
    private static long _created = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
    private static int _next;

    public static string PaymentSucceeded(string paymentIntentId, string merchant, long amount, string currency = "eur") =>
        Payload("payment_intent.succeeded", null, new JsonObject
        {
            ["id"] = paymentIntentId, ["object"] = "payment_intent", ["amount"] = amount, ["currency"] = currency,
            ["metadata"] = new JsonObject { ["merchant"] = merchant },
        });

    /// <param name="transactions">The dispute's balance transactions: (amount, fee).</param>
    public static string Dispute(string type, string disputeId, string paymentIntentId, long amount, string status, params (long Amount, long Fee)[] transactions) =>
        Payload(type, null, new JsonObject
        {
            ["id"] = disputeId, ["object"] = "dispute", ["amount"] = amount, ["currency"] = "eur",
            ["payment_intent"] = paymentIntentId, ["status"] = status,
            ["balance_transactions"] = new JsonArray(transactions.Select(t => (JsonNode)new JsonObject
            {
                ["id"] = $"txn_{Interlocked.Increment(ref _next)}", ["object"] = "balance_transaction",
                ["amount"] = t.Amount, ["fee"] = t.Fee, ["currency"] = "eur",
            }).ToArray()),
        });

    public static string ChargeRefunded(string chargeId) =>
        Payload("charge.refunded", null, new JsonObject { ["id"] = chargeId, ["object"] = "charge", ["amount"] = 1000, ["currency"] = "eur" });

    /// <summary>An account.updated whose payload says payouts are off; the handler must ask Stripe instead.</summary>
    public static string AccountUpdated(string accountId) =>
        Payload("account.updated", accountId, new JsonObject { ["id"] = accountId, ["object"] = "account", ["payouts_enabled"] = false });

    public static string ConnectedPayout(string type, string account, string? ledgerPayoutId) =>
        Payload(type, account, new JsonObject
        {
            ["id"] = $"po_stripe_{Interlocked.Increment(ref _next)}", ["object"] = "payout", ["amount"] = 1000, ["currency"] = "eur",
            ["status"] = type == "payout.paid" ? "paid" : "failed",
            ["metadata"] = ledgerPayoutId is null ? new JsonObject() : new JsonObject { ["ledger_payout"] = ledgerPayoutId },
        });

    public static Event Parse(string payload) => EventUtility.ParseEvent(payload, throwOnApiVersionMismatch: false);

    private static string Payload(string type, string? account, JsonObject data) =>
        new JsonObject
        {
            ["id"] = $"evt_{Interlocked.Increment(ref _next)}",
            ["object"] = "event",
            ["api_version"] = StripeConfiguration.ApiVersion,
            ["created"] = Interlocked.Increment(ref _created),
            ["type"] = type,
            ["account"] = account,
            ["data"] = new JsonObject { ["object"] = data },
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}
