namespace PayoutLedger.Domain.Payments;

/// <summary>
/// What the platform charges, and the smallest payout. Every fee comes out in whole cents: the
/// fixed fees must be whole cents, and the percentage part is rounded to cents.
/// </summary>
public sealed record FeeSchedule
{
    public FeeSchedule(decimal percent, decimal fixedFee, decimal chargebackFee, decimal minimumPayout)
    {
        if (percent is < 0 or >= 1)
            throw new DomainException($"The processing percentage must be from 0 up to 1 (100%), not {percent}.");
        Percent = percent;
        FixedFee = Money.RequireCents(fixedFee, "The fixed processing fee");
        ChargebackFee = Money.RequireCents(chargebackFee, "The chargeback fee");
        // Positive, so a zero or negative balance (a merchant who owes the platform) is never paid out.
        MinimumPayout = Money.RequirePositive(minimumPayout, "The minimum payout");
    }

    /// <summary>2.9% + 0.30 per payment, 15.00 per chargeback, payouts from 1.00.</summary>
    public static FeeSchedule Default { get; } = new(0.029m, 0.30m, 15.00m, 1.00m);

    public decimal Percent { get; }
    public decimal FixedFee { get; }
    public decimal ChargebackFee { get; }
    public decimal MinimumPayout { get; }

    public decimal ProcessingFee(decimal gross) => Money.ToCents(gross * Percent) + FixedFee;
}
