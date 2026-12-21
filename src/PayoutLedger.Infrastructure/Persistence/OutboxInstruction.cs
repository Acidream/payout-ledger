using PayoutLedger.Application;

namespace PayoutLedger.Infrastructure.Persistence;

public enum OutboxStatus
{
    /// <summary>Waiting to be carried out, now or at <see cref="OutboxInstruction.NextAttemptAt"/>.</summary>
    Pending,
    Done,
    /// <summary>
    /// The processor refused it. A Send is over: the payout was failed instead. A Return leaves the
    /// money on the merchant's side: reconciliation reports it and tries it again.
    /// </summary>
    Failed,
    /// <summary>Temporary errors went on too long; reconciliation looks at it again.</summary>
    GaveUp,
}

/// <summary>A row of the outbox: a <see cref="PayoutInstruction"/> and how carrying it out went.</summary>
public sealed class OutboxInstruction
{
    private OutboxInstruction() => (PayoutId, MerchantId) = (null!, null!); // for EF Core

    public OutboxInstruction(PayoutInstruction instruction, DateTimeOffset now) =>
        (Kind, PayoutId, MerchantId, Amount, CreatedAt, NextAttemptAt) =
        (instruction.Kind, instruction.PayoutId, instruction.MerchantId, instruction.Amount, now, now);

    public long Id { get; private set; }
    public PayoutInstructionKind Kind { get; private set; }
    public string PayoutId { get; private set; }
    public string MerchantId { get; private set; }
    public decimal Amount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public OutboxStatus Status { get; private set; } = OutboxStatus.Pending;
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public PayoutInstruction ToInstruction() => new(Kind, PayoutId, MerchantId, Amount);

    public void Complete(DateTimeOffset now) => (Status, CompletedAt, LastError) = (OutboxStatus.Done, now, null);

    public void Fail(string error, DateTimeOffset now) => (Status, CompletedAt, LastError) = (OutboxStatus.Failed, now, error);

    /// <summary>Tries again later, waiting twice as long each time, and gives up after <paramref name="maxAttempts"/>.</summary>
    public void RetryLater(string error, DateTimeOffset now, int maxAttempts)
    {
        Attempts++;
        LastError = error;
        if (Attempts >= maxAttempts)
            Status = OutboxStatus.GaveUp;
        else
            NextAttemptAt = now + TimeSpan.FromSeconds(5 * Math.Pow(2, Attempts));
    }

    /// <summary>Puts an instruction that gave up, or a refused Return, back in the queue.</summary>
    public void Requeue(DateTimeOffset now) => (Status, Attempts, NextAttemptAt, CompletedAt) = (OutboxStatus.Pending, 0, now, null);
}
