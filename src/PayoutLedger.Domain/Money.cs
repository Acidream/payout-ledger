namespace PayoutLedger.Domain;

/// <summary>
/// Rules for amounts. There is one currency; amounts are <see cref="decimal"/>, never double.
/// </summary>
public static class Money
{
    /// <summary>
    /// Decimal places an amount may have. Every posting is kept exactly, so an entry that sums to
    /// zero here still sums to zero once stored; an amount with more places is refused, not rounded.
    /// </summary>
    public const int Places = 4;

    /// <summary>Returns <paramref name="amount"/> if it is positive and has at most <see cref="Places"/> decimal places.</summary>
    public static decimal RequirePositive(decimal amount, string what)
    {
        if (amount <= 0)
            throw new DomainException($"{what} must be positive, not {amount}.");
        if (decimal.Round(amount, Places) != amount)
            throw new DomainException($"{what} {amount} has more than {Places} decimal places.");
        return amount;
    }

    /// <summary>Returns <paramref name="amount"/> if it is zero or more and in whole cents, as every fee is.</summary>
    public static decimal RequireCents(decimal amount, string what)
    {
        if (amount < 0)
            throw new DomainException($"{what} cannot be negative, not {amount}.");
        if (decimal.Round(amount, 2) != amount)
            throw new DomainException($"{what} {amount} is not in whole cents.");
        return amount;
    }

    /// <summary>Rounds to cents, halves away from zero.</summary>
    public static decimal ToCents(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
