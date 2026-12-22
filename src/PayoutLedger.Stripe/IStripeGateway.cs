using Stripe;

namespace PayoutLedger.Stripe;

/// <summary>
/// Stripe refused a request for good: the same request again gets the same answer. Not a conflict, a
/// rate limit, or an API key that is wrong, expired or lacks a permission: those pass, or are put right.
/// </summary>
public sealed class StripeRefusedException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="Amount">What was captured, in the smallest currency unit.</param>
/// <param name="ProcessorFee">Stripe's fee on the charge, in <paramref name="FeeCurrency"/>'s smallest unit.</param>
/// <param name="AvailableOn">When Stripe makes the money available in the platform's balance.</param>
public sealed record ChargeFacts(long Amount, string Currency, long ProcessorFee, string FeeCurrency, DateTimeOffset AvailableOn);

public sealed record AccountFacts(string Id, bool PayoutsEnabled);

/// <param name="Destination">The connected account it went to.</param>
public sealed record TransferFacts(string Id, string Destination, long Amount, long AmountReversed)
{
    /// <summary>All of it is back on the platform's balance.</summary>
    public bool IsReversed => AmountReversed >= Amount;
}

/// <param name="Status">Stripe's payout status: pending, in_transit, paid, failed or canceled.</param>
public sealed record ConnectedPayoutFacts(string Id, string Status);

public sealed record BalanceFacts(long Available, long Pending);

/// <summary>
/// Every call the integration makes to Stripe. Implemented with Stripe.net by <see cref="StripeGateway"/>,
/// and by a fake in the tests. Calls that move money have an idempotency key, made from the ledger
/// payout's id: called again within 24 hours, Stripe returns what it answered the first time, an error
/// too. So a call that is to be decided anew after a refusal takes a <c>requestKey</c> that changes with
/// each one. Stripe removes a key after 24 hours and takes a later call as new, so a caller that may retry
/// later looks for what an earlier call made (<see cref="FindTransferAsync"/>, <see cref="FindConnectedPayoutAsync"/>) first.
/// Errors: <see cref="StripeRefusedException"/> is final; anything else may succeed on a retry.
/// </summary>
public interface IStripeGateway
{
    /// <summary>The PaymentIntent's latest charge and its balance transaction. Throws <see cref="Application.NotFoundException"/> while Stripe has not made them yet.</summary>
    Task<ChargeFacts> GetPaymentChargeAsync(string paymentIntentId, CancellationToken cancellationToken);

    /// <summary>The account as it is now: payouts enabled only if it can take transfers and pay out.</summary>
    Task<AccountFacts> GetAccountAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>Events created after <paramref name="createdAfter"/>, oldest first: the platform's if <paramref name="account"/> is null, else that connected account's.</summary>
    Task<IReadOnlyList<Event>> ListEventsAsync(string? account, DateTimeOffset createdAfter, CancellationToken cancellationToken);

    Task<BalanceFacts> GetPlatformBalanceAsync(string currency, CancellationToken cancellationToken);

    /// <summary>The transfer made for a ledger payout (its transfer group is the payout's id), if any.</summary>
    Task<TransferFacts?> FindTransferAsync(string payoutId, CancellationToken cancellationToken);

    /// <summary>The payout made on the merchant's account for a ledger payout, if any.</summary>
    /// <param name="createdAfter">When the ledger made its payout: Stripe's cannot be older, so older ones are not looked at.</param>
    Task<ConnectedPayoutFacts?> FindConnectedPayoutAsync(string account, string payoutId, DateTimeOffset createdAfter, CancellationToken cancellationToken);

    /// <summary>Moves the payout's amount from the platform to the merchant's account. Refused, it is never asked again: the payout has failed.</summary>
    Task SendTransferAsync(string payoutId, string account, long amount, string currency, CancellationToken cancellationToken);

    /// <summary>Pays the amount out from the merchant's account to their bank.</summary>
    Task CreateConnectedPayoutAsync(string payoutId, string account, long amount, string currency, string requestKey, CancellationToken cancellationToken);

    /// <summary>Takes back what is left of the payout's transfer. Does nothing if there is no transfer or it is reversed already.</summary>
    Task ReverseTransferAsync(string payoutId, string requestKey, CancellationToken cancellationToken);

    /// <summary>Creates a Custom connected account filled with Stripe's test-mode data. Returns its id.</summary>
    Task<string> CreateTestMerchantAsync(string country, string currency, CancellationToken cancellationToken);

    /// <summary>Takes a test card payment for the merchant on the platform's account. Returns the PaymentIntent's id.</summary>
    /// <param name="paymentMethod">One of Stripe's test payment methods, e.g. <c>pm_card_createDispute</c> for a payment that will be disputed.</param>
    Task<string> CreateTestPaymentAsync(string account, long amount, string currency, string paymentMethod, CancellationToken cancellationToken);
}
