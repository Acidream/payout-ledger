namespace PayoutLedger.Domain.Payments;

public sealed record FeeSchedule(decimal Percent, decimal FixedFee, decimal ChargebackFee, decimal MinimumPayout)
{
    /// <summary>2.9% + 0.30 per payment, 15.00 per chargeback, payouts from 1.00.</summary>
    public static FeeSchedule Default { get; } = new(0.029m, 0.30m, 15.00m, 1.00m);

    public decimal ProcessingFee(decimal gross) =>
        Math.Round(gross * Percent, 2, MidpointRounding.AwayFromZero) + FixedFee;
}
