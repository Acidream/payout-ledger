namespace PayoutLedger.Application;

public enum PayoutInstructionKind
{
    /// <summary>Send the payout's amount to the merchant.</summary>
    Send = 1,

    /// <summary>The payout failed at the merchant's bank: take the money back, then fail the payout in the ledger.</summary>
    Return = 2,
}

/// <summary>
/// Something the payment processor must do for a payout. It is written in the same unit as the
/// ledger change that calls for it, and carried out only after that unit commits, because a call
/// to the processor cannot be rolled back and a unit may run more than once.
/// </summary>
/// <param name="PayoutId">The payout's <see cref="Domain.ExternalId"/>, also the processor's idempotency key.</param>
/// <param name="MerchantId">The merchant's <see cref="Domain.ExternalId"/>: their processor account.</param>
public sealed record PayoutInstruction(PayoutInstructionKind Kind, string PayoutId, string MerchantId, decimal Amount);

/// <summary>The outbox: where use cases leave <see cref="PayoutInstruction"/>s. Implemented in Infrastructure.</summary>
public interface IPayoutInstructions
{
    /// <summary>
    /// Adds the instruction to the current unit. Only one instruction of each kind is kept per
    /// payout, so a retried unit or event does not send money twice.
    /// </summary>
    Task EnqueueAsync(PayoutInstruction instruction, CancellationToken cancellationToken);
}
