using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Infrastructure.Persistence;
using Stripe;

namespace PayoutLedger.Stripe;

public enum EventOutcome
{
    /// <summary>The ledger took it (or had it already).</summary>
    Handled,

    /// <summary>Nothing for the ledger to do.</summary>
    Ignored,

    /// <summary>
    /// A rule refused it, or Stripe refused a request it needed; it is kept in <see cref="StripeEventIssue"/>s
    /// for someone to look at and for reconciliation to retry.
    /// </summary>
    Refused,
}

/// <summary>
/// Runs an event through <see cref="StripeEventHandler"/> and keeps what the ledger refused. Used
/// alike by the webhooks, by reconciliation's replay and by its retry of recorded issues.
/// <see cref="NotFoundException"/> is not caught: the caller lets Stripe retry, waits, or parks the
/// event (<see cref="ParkAsync"/>). Other errors (network, database) are not caught either: they may pass.
/// </summary>
public sealed class StripeEventProcessor(
    StripeEventHandler handler, PaymentsDbContext db, TimeProvider clock, ILogger<StripeEventProcessor> logger)
{
    public async Task<EventOutcome> ProcessAsync(Event stripeEvent, string payload, CancellationToken cancellationToken)
    {
        try
        {
            var handled = await handler.HandleAsync(stripeEvent, cancellationToken);
            await ResolveIssueAsync(stripeEvent.Id, cancellationToken);
            return handled ? EventOutcome.Handled : EventOutcome.Ignored;
        }
        catch (Exception ex) when (ex is DomainException or StripeRefusedException)
        {
            // Stripe refusing a request the handler made (e.g. an account the platform may no longer
            // read) is as final as a rule: no retry of the same event helps.
            var reason = ex is StripeRefusedException ? $"Stripe refused: {ex.Message}" : ex.Message;
            logger.LogError("Stripe event {EventId} ({Type}) refused: {Reason}", stripeEvent.Id, stripeEvent.Type, reason);
            await RecordIssueAsync(stripeEvent, payload, reason, cancellationToken);
            return EventOutcome.Refused;
        }
    }

    /// <summary>
    /// Keeps an event that still refers to something not known, so a replay can go on past it;
    /// reconciliation retries it with the refused ones until it posts.
    /// </summary>
    public Task ParkAsync(Event stripeEvent, string payload, string reason, CancellationToken cancellationToken)
    {
        logger.LogWarning("Stripe event {EventId} ({Type}) parked: {Reason}", stripeEvent.Id, stripeEvent.Type, reason);
        return RecordIssueAsync(stripeEvent, payload, $"Waits: {reason}", cancellationToken);
    }

    private async Task RecordIssueAsync(Event stripeEvent, string payload, string reason, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        if (await db.StripeEventIssues.SingleOrDefaultAsync(i => i.EventId == stripeEvent.Id, cancellationToken) is { } issue)
            issue.StillRefused(reason);
        else
            db.StripeEventIssues.Add(new StripeEventIssue(stripeEvent.Id, stripeEvent.Type, stripeEvent.Account, reason, payload, clock.GetUtcNow()));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The same event delivered twice at once: fine if the other delivery recorded it.
            db.ChangeTracker.Clear();
            if (!await db.StripeEventIssues.AnyAsync(i => i.EventId == stripeEvent.Id, cancellationToken))
                throw;
        }
    }

    private async Task ResolveIssueAsync(string eventId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        if (await db.StripeEventIssues.SingleOrDefaultAsync(i => i.EventId == eventId && i.ResolvedAt == null, cancellationToken) is { } issue)
        {
            issue.Resolve(clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
