namespace PayoutLedger.Stripe;

/// <summary>Settings for the Stripe integration. Keys come from user-secrets or environment variables, never from files in the repo.</summary>
public sealed class StripeOptions
{
    /// <summary>The platform's secret key. Test mode only: <c>sk_test_…</c> or <c>rk_test_…</c>.</summary>
    public string SecretKey { get; set; } = "";

    /// <summary>Signing secret of the endpoint for the platform's own events (<c>/stripe/webhooks</c>).</summary>
    public string WebhookSecret { get; set; } = "";

    /// <summary>Signing secret of the endpoint for connected accounts' events (<c>/stripe/connect-webhooks</c>).</summary>
    public string ConnectWebhookSecret { get; set; } = "";

    /// <summary>The ledger's one currency, as Stripe writes it (e.g. <c>eur</c>). Events in any other are refused.</summary>
    public string Currency { get; set; } = "eur";

    /// <summary>Country of the test merchants onboarding creates (e.g. <c>DE</c>).</summary>
    public string MerchantCountry { get; set; } = "DE";

    public TimeSpan OutboxInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan SettleInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the payout run starts. Payouts are once a day whatever this is: their ids name the day.</summary>
    public TimeSpan PayoutInterval { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How far back reconciliation reads an account's events the first time, before it has a cursor
    /// for it. Older events are from before the ledger knew the account. Stripe keeps 30 days at most.
    /// </summary>
    public TimeSpan FirstReplayWindow { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// How long replay waits for an event that refers to something not known yet (a dispute before its
    /// payment, say). Younger, it stops the account's replay there, to run it in order next time. Older,
    /// it is kept as an issue and the replay goes on past it, so one event can never hold up the rest.
    /// </summary>
    public TimeSpan ParkWaitingEventsAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>A payout in transit longer than this is looked up at Stripe by reconciliation.</summary>
    public TimeSpan StuckPayoutAge { get; set; } = TimeSpan.FromDays(3);

    /// <summary>Refuses settings the integration cannot run with, above all a live key.</summary>
    public void Validate(bool webhooks)
    {
        if (SecretKey.StartsWith("sk_live_", StringComparison.Ordinal) || SecretKey.StartsWith("rk_live_", StringComparison.Ordinal))
            throw new InvalidOperationException("This sample runs in Stripe test mode only: use a test key (sk_test_…), not a live one.");
        if (!SecretKey.StartsWith("sk_test_", StringComparison.Ordinal) && !SecretKey.StartsWith("rk_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Set Stripe:SecretKey to a Stripe test key (sk_test_…).");
        if (webhooks && (WebhookSecret.Length == 0 || ConnectWebhookSecret.Length == 0))
            throw new InvalidOperationException("Set Stripe:WebhookSecret and Stripe:ConnectWebhookSecret (whsec_…).");
        StripeAmounts.RequireSupported(Currency);
    }
}
