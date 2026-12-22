using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Payments;
using PayoutLedger.Infrastructure.Persistence;

namespace PayoutLedger.Stripe;

/// <summary>
/// Carries out the outbox's <see cref="PayoutInstruction"/>s at Stripe, after the units that wrote
/// them have committed. Running an instruction again, after a crash or a temporary error, does not
/// move money twice: every call has an idempotency key made from the payout's id, and as Stripe forgets
/// those after 24 hours while an instruction can be tried again later than that (requeued by
/// reconciliation), the runner also looks for what Stripe made before making it.
/// </summary>
public sealed class PayoutInstructionRunner(
    PaymentsDbContext db, IStripeGateway stripe, IServiceScopeFactory scopes, StripeOptions options,
    TimeProvider clock, ILogger<PayoutInstructionRunner> logger)
{
    /// <summary>Temporary errors in a row before an instruction is left to reconciliation.</summary>
    public const int MaxAttempts = 8;

    /// <summary>Runs the instructions that are due. Returns how many it looked at.</summary>
    public async Task<int> RunDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = await db.OutboxInstructions
            .Where(o => o.Status == OutboxStatus.Pending && o.NextAttemptAt <= now)
            .OrderBy(o => o.Id)
            .Take(20)
            .ToListAsync(cancellationToken);
        foreach (var instruction in due)
        {
            await RunAsync(instruction, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        return due.Count;
    }

    private async Task RunAsync(OutboxInstruction instruction, CancellationToken cancellationToken)
    {
        try
        {
            if (instruction.Kind == PayoutInstructionKind.Send)
                await SendAsync(instruction, cancellationToken);
            else
                await ReturnAsync(instruction, cancellationToken);
        }
        catch (Exception ex) when (ex is StripeRefusedException or DomainException)
        {
            // Stripe would not take back a Return's transfer, or not even answer what became of a Send. The
            // payout stays as it is in the ledger; reconciliation reports it and tries it again each run.
            logger.LogError("Payout instruction {Kind} {PayoutId} failed for good: {Error}", instruction.Kind, instruction.PayoutId, ex.Message);
            instruction.Fail(ex.Message, clock.GetUtcNow());
        }
        // Not "ex is not OperationCanceledException": an HTTP timeout is one too, and is only temporary.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Payout instruction {Kind} {PayoutId} will be tried again", instruction.Kind, instruction.PayoutId);
            instruction.RetryLater(ex.Message, clock.GetUtcNow(), MaxAttempts);
        }
    }

    /// <summary>
    /// Transfer to the merchant's account, then pay out from it, each unless an earlier attempt made it
    /// already. Refused for good: the money goes back to the merchant's available balance.
    /// </summary>
    private async Task SendAsync(OutboxInstruction instruction, CancellationToken cancellationToken)
    {
        // The ledger may have failed the payout already, e.g. when this runner stopped after failing it
        // and before saving this row: its money is back in the merchant's balance, so sending it now
        // would pay it twice.
        if (await PayoutStatusAsync(instruction.PayoutId, cancellationToken) is not PayoutStatus.InTransit and var status)
        {
            instruction.Fail($"Not sent: the payout is {status} in the ledger.", clock.GetUtcNow());
            return;
        }

        long amount;
        try
        {
            amount = StripeAmounts.ToMinorUnits(instruction.Amount);
        }
        catch (DomainException ex)
        {
            await FailInLedgerAsync(instruction, ex.Message, cancellationToken); // nothing was sent
            return;
        }

        var transfer = await stripe.FindTransferAsync(instruction.PayoutId, cancellationToken);
        if (transfer is not null && (transfer.Destination != instruction.MerchantId || transfer.Amount != amount))
        {
            // Made under the same id for another payout, say by a ledger whose database is gone. This
            // payout's money has not moved, and that transfer is not its to pay out or to take back.
            await FailInLedgerAsync(instruction, $"Stripe has another payout's transfer under this id: {transfer.Id} of {transfer.Amount} to {transfer.Destination}.", cancellationToken);
            return;
        }
        if (transfer is null)
        {
            try
            {
                await stripe.SendTransferAsync(instruction.PayoutId, instruction.MerchantId, amount, options.Currency, cancellationToken);
            }
            catch (StripeRefusedException ex)
            {
                await FailInLedgerAsync(instruction, $"Transfer refused: {ex.Message}", cancellationToken);
                return;
            }
        }

        if (await stripe.FindConnectedPayoutAsync(instruction.MerchantId, instruction.PayoutId, instruction.CreatedAt, cancellationToken) is null)
        {
            if (transfer is { IsReversed: true })
            {
                // Taken back after an earlier attempt, by this runner or by hand in Stripe's dashboard.
                await FailInLedgerAsync(instruction, "Its transfer was taken back, and no payout was made from it.", cancellationToken);
                return;
            }

            try
            {
                await stripe.CreateConnectedPayoutAsync(instruction.PayoutId, instruction.MerchantId, amount, options.Currency, instruction.RequestKey, cancellationToken);
            }
            catch (StripeRefusedException ex)
            {
                // The money reached the merchant's Stripe balance but cannot leave it: take it back first.
                try
                {
                    await stripe.ReverseTransferAsync(instruction.PayoutId, instruction.RequestKey, cancellationToken);
                }
                catch (StripeRefusedException reversal)
                {
                    // The money stays on the merchant's Stripe balance. Failing the payout in the ledger
                    // would return it to their available balance and the next run would send it again,
                    // so the payout stays in transit, and reconciliation reports it and tries it again.
                    var error = $"Payout refused: {ex.Message}; taking the transfer back refused too: {reversal.Message}";
                    logger.LogError("Payout {PayoutId} is stuck on the merchant's Stripe balance: {Error}", instruction.PayoutId, error);
                    instruction.Fail(error, clock.GetUtcNow());
                    return;
                }
                await FailInLedgerAsync(instruction, $"Payout refused: {ex.Message}", cancellationToken);
                return;
            }
        }

        instruction.Complete(clock.GetUtcNow());
    }

    /// <summary>The payout failed at the bank: take the transfer back, then return the money in the ledger.</summary>
    private async Task ReturnAsync(OutboxInstruction instruction, CancellationToken cancellationToken)
    {
        await stripe.ReverseTransferAsync(instruction.PayoutId, instruction.RequestKey, cancellationToken);
        await FailPayoutAsync(instruction.PayoutId, cancellationToken);
        instruction.Complete(clock.GetUtcNow());
    }

    private async Task FailInLedgerAsync(OutboxInstruction instruction, string error, CancellationToken cancellationToken)
    {
        logger.LogError("Payout {PayoutId} failed, its money returns to the merchant: {Error}", instruction.PayoutId, error);
        await FailPayoutAsync(instruction.PayoutId, cancellationToken);
        instruction.Fail(error, clock.GetUtcNow());
    }

    /// <summary>In a scope of its own: the use case runs its own transaction, apart from this runner's outbox rows.</summary>
    private async Task FailPayoutAsync(string payoutId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsService>().FailPayoutAsync(payoutId, cancellationToken);
    }

    private async Task<PayoutStatus> PayoutStatusAsync(string payoutId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<PaymentsService>().GetPayoutAsync(payoutId, cancellationToken)).Status;
    }
}
