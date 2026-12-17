using PayoutLedger.Application;
using PayoutLedger.Domain;

namespace PayoutLedger.Stripe;

/// <summary>What a person starts by hand in the test-mode sample: onboarding a merchant and taking a test payment.</summary>
public sealed class StripeCommands(PaymentsService payments, IStripeGateway stripe, StripeOptions options)
{
    /// <summary>
    /// Creates a Custom connected account with Stripe's test data and registers it as a merchant.
    /// Payouts stay disabled until Stripe enables the account; <c>account.updated</c> tells the ledger.
    /// A real platform would collect these details with Stripe's embedded onboarding or its own forms.
    /// </summary>
    public async Task<Merchant> OnboardTestMerchantAsync(CancellationToken cancellationToken)
    {
        var accountId = await stripe.CreateTestMerchantAsync(options.MerchantCountry, options.Currency, cancellationToken);
        var account = await stripe.GetAccountAsync(accountId, cancellationToken);
        return await payments.RegisterMerchantAsync(accountId, account.PayoutsEnabled, cancellationToken);
    }

    /// <summary>
    /// Takes a test card payment for the merchant. The ledger records it when Stripe's
    /// <c>payment_intent.succeeded</c> event arrives, not here. The default test card,
    /// <c>pm_card_bypassPending</c>, makes the money available at once, so a test run can settle and
    /// pay out without waiting days for Stripe's schedule; <c>pm_card_createDispute</c> is disputed.
    /// </summary>
    public async Task<string> TakeTestPaymentAsync(
        string merchantId, decimal amount, CancellationToken cancellationToken, string paymentMethod = "pm_card_bypassPending")
    {
        await payments.GetMerchantAsync(merchantId, cancellationToken); // only for registered merchants
        return await stripe.CreateTestPaymentAsync(merchantId, StripeAmounts.ToMinorUnits(amount), options.Currency, paymentMethod, cancellationToken);
    }
}
