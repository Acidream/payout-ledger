using Microsoft.EntityFrameworkCore;
using PayoutLedger.Application;

namespace PayoutLedger.Infrastructure.Persistence;

/// <summary>
/// The outbox, in the same database and DbContext as the ledger, so an instruction is saved by the
/// same transaction as the entry that calls for it.
/// </summary>
internal sealed class EfPayoutInstructions(PaymentsDbContext db, TimeProvider clock) : IPayoutInstructions
{
    public async Task EnqueueAsync(PayoutInstruction instruction, CancellationToken cancellationToken)
    {
        // One per kind and payout; the unique index catches two units adding it at once.
        if (db.OutboxInstructions.Local.Any(o => o.Kind == instruction.Kind && o.PayoutId == instruction.PayoutId)
            || await db.OutboxInstructions.AnyAsync(o => o.Kind == instruction.Kind && o.PayoutId == instruction.PayoutId, cancellationToken))
            return;
        db.OutboxInstructions.Add(new OutboxInstruction(instruction, clock.GetUtcNow()));
    }
}
