using Microsoft.Extensions.Logging;
using PayoutLedger.Application;
using Stripe;

namespace PayoutLedger.Stripe;

/// <summary>
/// One webhook delivery, apart from HTTP. Stripe retries every delivery not answered with a 2xx,
/// for up to 3 days, so the answer says whether a retry could help:
/// <list type="bullet">
/// <item>400: the signature is missing or does not match: not from Stripe.</item>
/// <item>200: handled, ignored, or refused by a rule or by Stripe (kept as an issue, as a retry never succeeds).</item>
/// <item>500: it refers to something not known yet, e.g. a dispute before its payment: Stripe retries later.</item>
/// </list>
/// </summary>
public sealed class StripeWebhook(StripeEventProcessor processor, ILogger<StripeWebhook> logger)
{
    public async Task<int> ReceiveAsync(string payload, string? signatureHeader, string secret, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader)) // Stripe.net expects one
        {
            logger.LogWarning("Stripe webhook refused: no signature");
            return 400;
        }

        Event stripeEvent;
        try
        {
            // Events of another API version still parse; the handler reads only long-stable fields.
            stripeEvent = EventUtility.ConstructEvent(payload, signatureHeader, secret, throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            logger.LogWarning("Stripe webhook refused: {Reason}", ex.Message);
            return 400;
        }

        try
        {
            await processor.ProcessAsync(stripeEvent, payload, cancellationToken);
            return 200;
        }
        catch (NotFoundException ex)
        {
            logger.LogWarning("Stripe event {EventId} ({Type}) waits for Stripe's retry: {Reason}", stripeEvent.Id, stripeEvent.Type, ex.Message);
            return 500;
        }
    }
}
