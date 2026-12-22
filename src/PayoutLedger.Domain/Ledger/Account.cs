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

    /// <summary>Fees the payment processor charges the platform: an expense, so normally positive.</summary>
    public static readonly Account ProcessorFees = new("platform:processor_fees");

    /// <summary>What the platform has taken out of the processor to its own bank. Only adjustments post to it.</summary>
    public static readonly Account Bank = new("platform:bank");

    /// <summary>The platform's own accounts, one of each.</summary>
    public static readonly IReadOnlyList<Account> Platform = [Cash, PayoutsInTransit, FeeRevenue, ProcessorFees, Bank];

    // A merchant's accounts are named by their Merchant.Id, the store's own id.

    /// <summary>Captured but not yet settled: owed to the merchant, not payable yet.</summary>
    public static Account MerchantPending(long merchantId) => new($"merchant:{merchantId}:pending");

    /// <summary>
    /// Settled and payable. Owed to the merchant, so normally negative in ledger terms.
    /// Chargebacks can push it past zero: the merchant then owes the platform.
    /// </summary>
    public static Account MerchantAvailable(long merchantId) => new($"merchant:{merchantId}:available");

    /// <summary>
    /// What the platform owes the merchant on one of their accounts, given its ledger balance:
    /// the sign flipped, as money owed is a credit. Negative when the merchant owes the platform.
    /// </summary>
    public static decimal OwedToMerchant(decimal ledgerBalance) => -ledgerBalance;
}
