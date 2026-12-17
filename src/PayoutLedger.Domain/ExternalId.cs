namespace PayoutLedger.Domain;

/// <summary>
/// The id a payment, payout or chargeback has outside this system: the processor's, or the one the
/// caller chose. Retries send it again, so it is what makes them safe. Inside, rows are joined by
/// the database's own numeric ids.
/// </summary>
public static class ExternalId
{
    public const int MaxLength = 64;

    public static string Require(string id, string kind) =>
        string.IsNullOrWhiteSpace(id) || id.Length > MaxLength
            ? throw new DomainException($"A {kind} id must be 1 to {MaxLength} characters, not '{id}'.")
            : id;
}
