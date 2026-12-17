namespace PayoutLedger.Domain.Ledger;

public sealed record Account(string Code)
{
    public override string ToString() => Code;
}

/// <summary>
/// The chart of accounts. Balances are debits minus credits, so money the platform holds is
/// positive and money it owes (to merchants) or earned (fees) is negative.
/// </summary>
public static class Accounts
{
    /// <summary>Cash at the processor / bank.</summary>
    public static readonly Account Cash = new("platform:cash");

    /// <summary>Payouts sent to the bank but not yet confirmed.</summary>
    public static readonly Account PayoutsInTransit = new("platform:payouts_in_transit");

    /// <summary>Processing and chargeback fees the platform keeps.</summary>
    public static readonly Account FeeRevenue = new("platform:fee_revenue");

    /// <summary>Captured but not yet settled: owed to the merchant, not payable yet.</summary>
    public static Account MerchantPending(string merchantId) => new($"merchant:{merchantId}:pending");

    /// <summary>
    /// Settled and payable. Owed to the merchant, so normally negative in ledger terms.
    /// Chargebacks can push it past zero: the merchant then owes the platform.
    /// </summary>
    public static Account MerchantAvailable(string merchantId) => new($"merchant:{merchantId}:available");
}
