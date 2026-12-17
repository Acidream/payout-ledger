using PayoutLedger.Application;
using PayoutLedger.Domain;
using Stripe;

namespace PayoutLedger.Stripe;

/// <summary>
/// Turns one Stripe event into the use case it calls for. Throws what the use cases throw:
/// <see cref="NotFoundException"/> when the event refers to something not known yet (Stripe should
/// retry), <see cref="DomainException"/> when the ledger refuses it (it never will take it).
/// </summary>
public sealed class StripeEventHandler(PaymentsService payments, IStripeGateway stripe, StripeOptions options)
{
    /// <summary>Metadata key on every PaymentIntent: the connected account of the merchant who sold.</summary>
    public const string MerchantKey = "merchant";

    /// <summary>Returns false for an event the ledger has nothing to do with.</summary>
    public async Task<bool> HandleAsync(Event stripeEvent, CancellationToken cancellationToken)
    {
        switch (stripeEvent.Type)
        {
            case EventTypes.PaymentIntentSucceeded:
                await CaptureAsync(Object<PaymentIntent>(stripeEvent), cancellationToken);
                return true;

            case EventTypes.ChargeDisputeFundsWithdrawn:
            {
                var dispute = Object<Dispute>(stripeEvent);
                RequireCurrency(dispute.Currency, dispute.Id);
                var paymentId = dispute.PaymentIntentId
                    ?? throw new DomainException($"Dispute {dispute.Id} is not on a PaymentIntent.");
                // The withdrawal's balance transaction carries Stripe's dispute fee.
                var fee = Withdrawals(dispute).Sum(t => t.Fee);
                await payments.OpenChargebackAsync(dispute.Id, paymentId, StripeAmounts.ToDecimal(dispute.Amount),
                    StripeAmounts.ToDecimal(fee), cancellationToken);
                return true;
            }

            case EventTypes.ChargeDisputeFundsReinstated:
            {
                var dispute = Object<Dispute>(stripeEvent);
                RequireCurrency(dispute.Currency, dispute.Id);
                // A reinstatement's fee is negative when Stripe gives its dispute fee back.
                var returned = Math.Max(0, -dispute.BalanceTransactions.Where(t => t.Amount > 0).Sum(t => t.Fee));
                await payments.WinChargebackAsync(dispute.Id, StripeAmounts.ToDecimal(returned), cancellationToken);
                return true;
            }

            case EventTypes.ChargeDisputeClosed:
            {
                // Won disputes are posted by funds_reinstated, when the money actually comes back.
                var dispute = Object<Dispute>(stripeEvent);
                if (dispute.Status != "lost")
                    return false;
                await payments.LoseChargebackAsync(dispute.Id, cancellationToken);
                return true;
            }

            case EventTypes.ChargeRefunded:
                throw new DomainException(
                    $"Charge {Object<Charge>(stripeEvent).Id} was refunded, and refunds are not in this sample: the ledger no longer matches Stripe.");

            case EventTypes.AccountUpdated:
            {
                // The payload is a snapshot that may be older than one already handled: ask Stripe for now.
                var accountId = stripeEvent.Account ?? Object<Account>(stripeEvent).Id;
                var account = await stripe.GetAccountAsync(accountId, cancellationToken);
                await payments.SetPayoutsEnabledAsync(accountId, account.PayoutsEnabled, cancellationToken);
                return true;
            }

            case EventTypes.PayoutPaid:
            {
                if (LedgerPayoutId(stripeEvent) is not { } paid)
                    return false;
                // Stripe does not send events in order, and a failure is its last word on a payout: a
                // payout.paid that arrives after the payout was returned is old news.
                if ((await payments.GetPayoutAsync(paid, cancellationToken)).Status == Domain.Payments.PayoutStatus.Failed)
                    return false;
                await payments.ConfirmPayoutAsync(paid, cancellationToken);
                return true;
            }

            case EventTypes.PayoutFailed:
                // Also after payout.paid: a bank can send the money back days after Stripe called it paid.
                if (LedgerPayoutId(stripeEvent) is not { } failed)
                    return false;
                await payments.ReportPayoutFailedAsync(failed, cancellationToken);
                return true;

            default:
                return false;
        }
    }

    private async Task CaptureAsync(PaymentIntent intent, CancellationToken cancellationToken)
    {
        RequireCurrency(intent.Currency, intent.Id);
        var merchant = intent.Metadata?.GetValueOrDefault(MerchantKey)
            ?? throw new DomainException($"PaymentIntent {intent.Id} names no merchant (metadata '{MerchantKey}').");

        // Read outside the ledger's transaction: a unit that runs again must not call Stripe again.
        var charge = await stripe.GetPaymentChargeAsync(intent.Id, cancellationToken);
        RequireCurrency(charge.FeeCurrency, intent.Id);
        await payments.RecordCaptureAsync(intent.Id, merchant, StripeAmounts.ToDecimal(charge.Amount),
            StripeAmounts.ToDecimal(charge.ProcessorFee), charge.AvailableOn, cancellationToken);
    }

    private static IEnumerable<BalanceTransaction> Withdrawals(Dispute dispute) => dispute.BalanceTransactions.Where(t => t.Amount < 0);

    /// <summary>Payouts the platform made carry the ledger payout's id; others (made in Stripe's dashboard) are not the ledger's.</summary>
    private static string? LedgerPayoutId(Event stripeEvent) =>
        Object<Payout>(stripeEvent).Metadata?.GetValueOrDefault(StripeGateway.LedgerPayoutKey);

    private void RequireCurrency(string currency, string objectId)
    {
        if (!string.Equals(currency, options.Currency, StringComparison.OrdinalIgnoreCase))
            throw new DomainException($"{objectId} is in {currency}, but the ledger keeps {options.Currency} only.");
    }

    private static T Object<T>(Event stripeEvent) where T : class =>
        stripeEvent.Data.Object as T
        ?? throw new DomainException($"Event {stripeEvent.Id} ({stripeEvent.Type}) does not carry a {typeof(T).Name}.");
}
