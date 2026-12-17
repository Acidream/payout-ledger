namespace PayoutLedger.Domain;

/// <summary>
/// Who sells. Known outside by their payment processor account (<see cref="ExternallyIdentified.ExternalId"/>);
/// their money is in the ledger accounts named after their <see cref="ExternallyIdentified.Id"/>
/// (see <see cref="Ledger.Accounts"/>).
/// </summary>
public sealed class Merchant : ExternallyIdentified
{
    private Merchant() { } // for loading from the store

    private Merchant(ExternalId externalId, bool payoutsEnabled) : base(externalId) => PayoutsEnabled = payoutsEnabled;

    /// <summary>
    /// Whether the processor lets this merchant receive money now. While false, their available
    /// balance waits: no payout is made.
    /// </summary>
    public bool PayoutsEnabled { get; private set; }

    public static Merchant Register(ExternalId externalId, bool payoutsEnabled) => new(externalId, payoutsEnabled);

    /// <summary>Returns false if it already was (a retry or an unchanged state).</summary>
    public bool SetPayoutsEnabled(bool enabled)
    {
        if (PayoutsEnabled == enabled)
            return false;
        PayoutsEnabled = enabled;
        return true;
    }
}
