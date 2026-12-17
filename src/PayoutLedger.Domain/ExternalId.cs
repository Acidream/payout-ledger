namespace PayoutLedger.Domain;

/// <summary>
/// The id a payment, payout or chargeback has outside this system: the processor's, or the one the
/// caller chose. Retries send it again, so it is what makes them safe. Inside, rows are joined by
/// their own numeric <see cref="ExternallyIdentified.Id"/>.
/// </summary>
public readonly record struct ExternalId
{
    public const int MaxLength = 64;

    public ExternalId(string value) =>
        Value = string.IsNullOrWhiteSpace(value) || value.Length > MaxLength
            ? throw new DomainException($"An id must be 1 to {MaxLength} characters, not '{value}'.")
            : value;

    public string Value { get; }

    public override string ToString() => Value;
}
