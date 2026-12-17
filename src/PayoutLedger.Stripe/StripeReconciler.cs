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
/// <item>Settles stuck payouts by what Stripe did with their transfer and payout, and requeues outbox instructions that gave up.</item>
/// <item>Retries events the ledger refused, in case their cause is gone (e.g. the merchant is registered now).</item>
/// <item>Compares the ledger's cash with the platform's Stripe balance.</item>
/// </list>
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

        await ReplayEventsAsync(null, report, cancellationToken);
        foreach (var merchant in merchants)
            await ReplayEventsAsync(merchant.ExternalId.Value, report, cancellationToken);

        await RequeueGivenUpInstructionsAsync(report, cancellationToken);
        await ResolveStuckPayoutsAsync(merchants, report, cancellationToken);
        await RetryIssuesAsync(report, cancellationToken);
        await CompareAsync(report, cancellationToken);

        foreach (var difference in report.Differences)
            logger.LogError("Reconciliation: {Difference}", difference);
        return report;
    }

    private async Task ReplayEventsAsync(string? account, ReconciliationReport report, CancellationToken cancellationToken)
    {
        var name = account ?? PlatformAccount;
        var cursor = await db.StripeEventCursors.FindAsync([name], cancellationToken);
        if (cursor is null)
            db.StripeEventCursors.Add(cursor = new StripeEventCursor(name));

        var now = clock.GetUtcNow();
        var from = cursor.ReadUpTo is { } readUpTo ? readUpTo - Overlap : now - options.FirstReplayWindow;
        var read = 0;
        foreach (var stripeEvent in await stripe.ListEventsAsync(account, from, cancellationToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<StripeEventProcessor>();
                // Events posted already are no-ops: the ledger allows one entry per operation and row.
                await processor.ProcessAsync(stripeEvent, stripeEvent.ToJson(), cancellationToken);
                read++;
            }
            catch (NotFoundException ex)
            {
                // Something it needs has not arrived: keep the cursor before it and try again next run.
                report.Differences.Add($"Replay of {name} stopped at event {stripeEvent.Id} ({stripeEvent.Type}): {ex.Message}");
                break;
            }
            cursor.ReadUpTo = new DateTimeOffset(DateTime.SpecifyKind(stripeEvent.Created, DateTimeKind.Utc));
        }

        await db.SaveChangesAsync(cancellationToken);
        if (read > 0)
            report.Actions.Add($"ran {read} event(s) of {name} through the handlers again");
    }

    private async Task RequeueGivenUpInstructionsAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        var givenUp = await db.OutboxInstructions.Where(o => o.Status == OutboxStatus.GaveUp).ToListAsync(cancellationToken);
        foreach (var instruction in givenUp)
        {
            instruction.Requeue(clock.GetUtcNow());
            report.Actions.Add($"requeued {instruction.Kind} of payout {instruction.PayoutId} (last error: {instruction.LastError})");
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ResolveStuckPayoutsAsync(IReadOnlyList<Merchant> merchants, ReconciliationReport report, CancellationToken cancellationToken)
    {
        var stuck = await InScope((s, ct) => s.GetPayoutsInTransitAsync(clock.GetUtcNow() - options.StuckPayoutAge, ct), cancellationToken);
        foreach (var payout in stuck)
        {
            var payoutId = payout.ExternalId.Value;
            var account = merchants.Single(m => m.Id == payout.MerchantId).ExternalId.Value;
            var send = await db.OutboxInstructions.AsNoTracking()
                .SingleOrDefaultAsync(o => o.Kind == PayoutInstructionKind.Send && o.PayoutId == payoutId, cancellationToken);

            if (await stripe.FindTransferAsync(payoutId, cancellationToken) is null)
            {
                if (send?.Status == OutboxStatus.Failed)
                {
                    await InScope((s, ct) => s.FailPayoutAsync(payoutId, ct), cancellationToken);
                    report.Actions.Add($"failed payout {payoutId}: Stripe refused its transfer");
                }
                else
                    report.Differences.Add($"Payout {payoutId} is in transit since {payout.CreatedAt:u} but no transfer was made (outbox: {send?.Status.ToString() ?? "none"}).");
                continue;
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
                case null:
                    report.Differences.Add($"Payout {payoutId} was transferred to {account} but not paid out from it.");
                    break;
                case var status:
                    report.Actions.Add($"payout {payoutId} is still {status} at Stripe");
                    break;
            }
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
                    report.Differences.Add($"Event {issue.EventId} ({issue.Type}) is still refused: {issue.Reason}");
                else
                    report.Actions.Add($"posted event {issue.EventId} ({issue.Type}), refused before");
            }
            catch (NotFoundException ex)
            {
                report.Differences.Add($"Event {issue.EventId} ({issue.Type}) still waits: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The platform's Stripe balance should be the ledger's cash, less what was already transferred
    /// to merchants for payouts the ledger still has in transit (their cash leaves the ledger only
    /// when the bank confirms them).
    /// </summary>
    private async Task CompareAsync(ReconciliationReport report, CancellationToken cancellationToken)
    {
        var ledgerCash = await InScope((s, ct) => s.GetLedgerBalanceAsync(Accounts.Cash, ct), cancellationToken);
        var inTransit = await InScope((s, ct) => s.GetPayoutsInTransitAsync(DateTimeOffset.MaxValue, ct), cancellationToken);
        var inTransitIds = inTransit.Select(p => p.ExternalId.Value).ToList();
        var transferred = await db.OutboxInstructions.AsNoTracking()
            .Where(o => o.Kind == PayoutInstructionKind.Send && o.Status == OutboxStatus.Done && inTransitIds.Contains(o.PayoutId))
            .SumAsync(o => o.Amount, cancellationToken);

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
