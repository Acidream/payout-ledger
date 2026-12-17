using PayoutLedger.Domain;

namespace PayoutLedger.Stripe;

/// <summary>
/// Stripe writes amounts as whole numbers of the currency's smallest unit (cents). The ledger keeps
/// decimals, so only currencies with two decimal places are supported.
/// </summary>
public static class StripeAmounts
{
    // Stripe's zero- and three-decimal currencies, and those it treats specially; see its currency docs.
    private static readonly HashSet<string> NotTwoDecimal =
    [
        "bif", "clp", "djf", "gnf", "jpy", "kmf", "krw", "mga", "pyg", "rwf", "ugx", "vnd", "vuv", "xaf", "xof", "xpf",
        "bhd", "jod", "kwd", "omr", "tnd", "isk", "huf", "twd",
    ];

    public static void RequireSupported(string currency)
    {
        if (currency.Length != 3 || currency != currency.ToLowerInvariant())
            throw new InvalidOperationException($"Stripe:Currency must be a lower-case ISO code such as 'eur', not '{currency}'.");
        if (NotTwoDecimal.Contains(currency))
            throw new InvalidOperationException($"The ledger keeps two decimal places; {currency} has another number.");
    }

    public static decimal ToDecimal(long minorUnits) => minorUnits / 100m;

    public static long ToMinorUnits(decimal amount) =>
        decimal.Round(amount, 2) == amount
            ? (long)(amount * 100)
            : throw new DomainException($"{amount} is not in whole cents, so Stripe cannot move it.");
}
