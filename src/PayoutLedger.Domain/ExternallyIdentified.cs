namespace PayoutLedger.Domain;

/// <summary>A merchant, payment, payout, chargeback or adjustment: known outside by its <see cref="ExternalId"/>, inside by its <see cref="Id"/>.</summary>
public abstract class ExternallyIdentified
{
    protected ExternallyIdentified() { } // for loading from the store

    protected ExternallyIdentified(ExternalId externalId) => ExternalId = externalId;

    /// <summary>Its own id, assigned when it is added to the store; 0 until then.</summary>
    public long Id { get; private set; }

    public ExternalId ExternalId { get; private set; }
}
