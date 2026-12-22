using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;
using PayoutLedger.Infrastructure.Persistence;
using Stripe;

namespace PayoutLedger.Stripe;

/// <summary>What a reconciliation run did, and what it could not explain.</summary>
public sealed class ReconciliationReport
{
    /// <summary>What was repaired or looked at.</summary>
    public List<string> Actions { get; } = [];

    /// <summary>Differences left after the repairs. Never posted: a person finds the cause and corrects it.</summary>
    public List<string> Differences { get; } = [];

    public bool IsClean => Differences.Count == 0;

    public override string ToString() =>
        string.Join(Environment.NewLine,
            Actions.Select(a => $"  repaired/checked: {a}")
                .Concat(Differences.Select(d => $"  DIFFERENCE: {d}"))
                .DefaultIfEmpty("  nothing to do"));
}

/// <summary>
/// Brings the ledger back in line with Stripe where Stripe's own records explain the drift, then
/// reports what is still different:
/// <list type="number">
/// <item>Replays events the webhooks missed, from a cursor per account, through the same handlers.</item>
/// <item>Requeues outbox instructions that gave up, or were refused and left money in between, and settles stuck payouts by what Stripe did with their transfer and payout.</item>
/// <item>Retries events the ledger refused, in case their cause is gone (e.g. the merchant is registered now).</item>
/// <item>Checks every balance against its postings, and compares the ledger's cash with the platform's Stripe balance.</item>
/// </list>
/// A step, or one account's replay, that fails is reported as a difference and the run goes on with
/// the next, so one broken event or call never stops the rest.
/// </summary>
public sealed class StripeReconciler(
    PaymentsDbContext db, IStripeGateway stripe, IServiceScopeFactory scopes, StripeOptions options,
    TimeProvider clock, ILogger<StripeReconciler> logger)
{
    /// <summary>The cursor's name for the platform's own events.</summary>
    public const string PlatformAccount = "platform";

    /// <summary>Events are read again from a little before the cursor, in case Stripe listed some late.</summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    public async Task<ReconciliationReport> RunAsync(CancellationToken cancellationToken)
    {
        var report = new ReconciliationReport();
        var merchants = await InScope((s, ct) => s.GetMerchantsAsync(ct), cancellationToken);

        await StepAsync($"Replay of {PlatformAccount}", () => ReplayEventsAsync(null, report, cancellationToken), report, cancellationToken);
        foreach (var merchant in merchants)
        {
            var account = merchant.ExternalId.Value;
            await StepAsync($"Replay of {account}", () => ReplayEventsAsync(account, report, cancellationToken), report, cancellationToken);
        }

        await StepAsync("Requeuing instructions", () => RequeueInstructionsAsync(report, cancellationToken), report, cancellationToken);
        await StepAsync("Resolving stuck payouts", () => ResolveStuckPayoutsAsync(merchants, report, cancellationToken), report, cancellationToken);
        await StepAsync("Retrying refused events", () => RetryIssuesAsync(report, cancellationToken), report, cancellationToken);
        await StepAsync("Checking balances", () => CheckBalancesAsync(report, cancellationToken), report, cancellationToken);
        await StepAsync("Comparing cash", () => CompareAsync(report, cancellationToken), report, cancellationToken);

        foreach (var difference in report.Differences)
            logger.LogError("Reconciliation: {Difference}", difference);
        return report;
    }

    private async Task StepAsync(string step, Func<Task> run, ReconciliationReport report, CancellationToken cancellationToken)
    {
        try
        {
            await run();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            db.ChangeTracker.Clear(); // what the step left unsaved must not be saved by the next one
            logger.LogError(ex, "Reconciliation: {Step} failed", step);
            report.Differences.Add($"{step} failed: {ex.Message}");
        }
    }

    private async Task ReplayEventsAsync(string? account, ReconciliationReport report, CancellationToken cancellationToken)
    {
        var name = account ?? PlatformAccount;
        var cursor = await db.StripeEventCursors.FindAsync([name], cancellationToken);
        var now = clock.GetUtcNow();
        if (cursor?.ReadUpTo is null)
        {
            // Saved before anything is read: were it left open until the first event, the window would
            // move on with the clock, and an outage longer than it would lose the events in between.
            if (cursor is null)
                db.StripeEventCursors.Add(cursor = new StripeEventCursor(name));
            cursor.ReadUpTo = now - options.FirstReplayWindow;
            await db.SaveChangesAsync(cancellationToken);
        }

        var from = cursor.ReadUpTo.Value - Overlap;
        var read = 0;
        foreach (var stripeEvent in await stripe.ListEventsAsync(account, from, cancellationToken))
        {
            var created = new DateTimeOffset(DateTime.SpecifyKind(stripeEvent.Created, DateTimeKind.Utc));
            await using var scope = scopes.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<StripeEventProcessor>();
            try
            {
                // Events posted already are no-ops: the ledger allows one entry per operation and row.
                await processor.ProcessAsync(stripeEvent, stripeEvent.ToJson(), cancellationToken);
                read++;
            }
            catch (NotFoundException ex) when (created < now - options.ParkWaitingEventsAfter)
            {
                // Waited long enough: what it needs may never come (its payment was refused, say).
                // Kept as an issue, retried below every run, so the events after it are not held up.
                await processor.ParkAsync(stripeEvent, stripeEvent.ToJson(), ex.Message, cancellationToken);
                report.Actions.Add($"kept event {stripeEvent.Id} ({stripeEvent.Type}) of {name} as an issue, as it still waits: {ex.Message}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Something it needs has not arrived yet, or a call failed that may pass: keep the cursor
                // before it, so the next run starts there again and keeps the events in order.
                report.Differences.Add($"Replay of {name} stopped at event {stripeEvent.Id} ({stripeEvent.Type}): {ex.Message}");
                break;
            }
            cursor.ReadUpTo = created;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (read > 0)
            report.Actions.Add($"ran {read} event(s) of {name} through the handlers again");
    }

    private async Task RequeueInstructionsAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        var givenUp = await db.OutboxInstructions.Where(o => o.Status == OutboxStatus.GaveUp).ToListAsync(cancellationToken);
        foreach (var instruction in givenUp)
        {
            instruction.Requeue(clock.GetUtcNow());
            report.Actions.Add($"requeued {instruction.Kind} of payout {instruction.PayoutId} (last error: {instruction.LastError})");
        }

        // A refused Return is a payout that came back and is still on the merchant's Stripe balance. No
        // other step sees it: the cash agrees, and a payout confirmed as paid before is not in transit.
        // A refused Send is over once its payout is failed; one still in transit is not paid, not
        // returned, and holds up the merchant's money.
        var inTransit = (await InScope((s, ct) => s.GetPayoutsInTransitAsync(DateTimeOffset.MaxValue, ct), cancellationToken))
            .Select(p => p.ExternalId.Value).ToList();
        var refused = await db.OutboxInstructions
            .Where(o => o.Status == OutboxStatus.Failed && (o.Kind == PayoutInstructionKind.Return || inTransit.Contains(o.PayoutId)))
            .ToListAsync(cancellationToken);
        foreach (var instruction in refused)
        {
            if (instruction.Kind == PayoutInstructionKind.Return)
                report.Differences.Add($"Payout {instruction.PayoutId} came back, but taking its {instruction.Amount:0.00} back from {instruction.MerchantId} was refused: {instruction.LastError} It is tried again.");
            else if ((await InScope((s, ct) => s.GetPayoutAsync(instruction.PayoutId, ct), cancellationToken)).Status == PayoutStatus.InTransit)
                report.Differences.Add($"Payout {instruction.PayoutId} of {instruction.Amount:0.00} to {instruction.MerchantId} was not paid out, and is still in transit: {instruction.LastError} It is tried again.");
            else
                continue; // the runner failed the payout, and finished with it, since the first look
            instruction.Requeue(clock.GetUtcNow());
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ResolveStuckPayoutsAsync(IReadOnlyList<Merchant> merchants, ReconciliationReport report, CancellationToken cancellationToken)
    {
        var stuck = await InScope((s, ct) => s.GetPayoutsInTransitAsync(clock.GetUtcNow() - options.StuckPayoutAge, ct), cancellationToken);
        foreach (var payout in stuck)
        {
            try
            {
                await ResolveStuckPayoutAsync(payout, merchants, report, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                report.Differences.Add($"Payout {payout.ExternalId} could not be checked: {ex.Message}");
            }
        }
    }

    private async Task ResolveStuckPayoutAsync(Domain.Payments.Payout payout, IReadOnlyList<Merchant> merchants, ReconciliationReport report, CancellationToken cancellationToken)
    {
        var payoutId = payout.ExternalId.Value;
        var account = merchants.Single(m => m.Id == payout.MerchantId).ExternalId.Value;
        var send = await db.OutboxInstructions.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Kind == PayoutInstructionKind.Send && o.PayoutId == payoutId, cancellationToken);

        if (await stripe.FindTransferAsync(payoutId, cancellationToken) is not { } transfer)
        {
            report.Differences.Add($"Payout {payoutId} is in transit since {payout.CreatedAt:u} but no transfer was made (outbox: {send?.Status.ToString() ?? "none"}).");
            return;
        }

        switch ((await stripe.FindConnectedPayoutAsync(account, payoutId, payout.CreatedAt, cancellationToken))?.Status)
        {
            case "paid":
                await InScope((s, ct) => s.ConfirmPayoutAsync(payoutId, ct), cancellationToken);
                report.Actions.Add($"confirmed payout {payoutId}: Stripe paid it");
                break;
            case "failed" or "canceled":
                await InScope((s, ct) => s.ReportPayoutFailedAsync(payoutId, ct), cancellationToken);
                report.Actions.Add($"returning payout {payoutId}: Stripe's payout failed");
                break;
            case null when transfer.IsReversed:
                await InScope((s, ct) => s.FailPayoutAsync(payoutId, ct), cancellationToken);
                report.Actions.Add($"failed payout {payoutId}: its transfer was taken back, and no payout was made from it");
                break;
            case null:
                report.Differences.Add($"Payout {payoutId} was transferred to {account} but not paid out from it.");
                break;
            case var status:
                report.Actions.Add($"payout {payoutId} is still {status} at Stripe");
                break;
        }
    }

    private async Task RetryIssuesAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        var issues = await db.StripeEventIssues.AsNoTracking().Where(i => i.ResolvedAt == null).OrderBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var issue in issues)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<StripeEventProcessor>();
                var outcome = await processor.ProcessAsync(EventUtility.ParseEvent(issue.Payload, throwOnApiVersionMismatch: false), issue.Payload, cancellationToken);
                if (outcome == EventOutcome.Refused)
                {
                    // Read again: it may be refused for another reason than the last time.
                    var reason = await db.StripeEventIssues.Where(i => i.Id == issue.Id).Select(i => i.Reason).SingleAsync(cancellationToken);
                    report.Differences.Add($"Event {issue.EventId} ({issue.Type}) is still refused: {reason}");
                }
                else
                    report.Actions.Add($"posted event {issue.EventId} ({issue.Type}), refused before");
            }
            catch (NotFoundException ex)
            {
                report.Differences.Add($"Event {issue.EventId} ({issue.Type}) still waits: {ex.Message}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                report.Differences.Add($"Event {issue.EventId} ({issue.Type}) could not be retried: {ex.Message}");
            }
        }
    }

    private async Task CheckBalancesAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        foreach (var (account, balance, postings) in await InScope((s, ct) => s.FindBalanceMismatchesAsync(ct), cancellationToken))
            report.Differences.Add($"The balance of {account} is {balance:0.00##}, but its postings add up to {postings:0.00##}.");
    }

    /// <summary>
    /// The platform's Stripe balance should be the ledger's cash, less what was already transferred
    /// to merchants for payouts the ledger still has in transit (their cash leaves the ledger only
    /// when the bank confirms them). What was transferred is asked of Stripe, not of the outbox: a
    /// transfer is made before its instruction is done, which waits for the payout after it.
    /// </summary>
    private async Task CompareAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        var ledgerCash = await InScope((s, ct) => s.GetLedgerBalanceAsync(Accounts.Cash, ct), cancellationToken);
        var inTransit = await InScope((s, ct) => s.GetPayoutsInTransitAsync(DateTimeOffset.MaxValue, ct), cancellationToken);
        long transferredMinor = 0;
        foreach (var payout in inTransit)
        {
            if (await stripe.FindTransferAsync(payout.ExternalId.Value, cancellationToken) is { } transfer)
                transferredMinor += transfer.Amount - transfer.AmountReversed;
        }
        var transferred = StripeAmounts.ToDecimal(transferredMinor);

        var balance = await stripe.GetPlatformBalanceAsync(options.Currency, cancellationToken);
        var atStripe = StripeAmounts.ToDecimal(balance.Available + balance.Pending);
        var expected = ledgerCash - transferred;
        report.Actions.Add($"compared cash: ledger {ledgerCash:0.00}, transferred for payouts in transit {transferred:0.00}, Stripe {atStripe:0.00} {options.Currency}");
        if (atStripe != expected)
            report.Differences.Add($"Stripe's balance is {atStripe:0.00} {options.Currency} but the ledger expects {expected:0.00}: {atStripe - expected:+0.00;-0.00} unexplained.");
    }

    /// <summary>Runs a use case in a scope of its own, so it has its own DbContext and transaction.</summary>
    private async Task<T> InScope<T>(Func<PaymentsService, CancellationToken, Task<T>> use, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<PaymentsService>(), cancellationToken);
    }

    private Task InScope(Func<PaymentsService, CancellationToken, Task> use, CancellationToken cancellationToken) =>
        InScope(async (s, ct) => { await use(s, ct); return 0; }, cancellationToken);
}
