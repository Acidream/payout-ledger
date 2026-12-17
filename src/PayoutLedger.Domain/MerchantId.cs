namespace PayoutLedger.Domain;

/// <summary>
/// Who sold. There is no merchants table: a merchant is known by this id, and their money is in
/// the accounts named after it (see <see cref="Ledger.Accounts"/>).
/// </summary>
public readonly record struct MerchantId
{
    public const int MaxLength = 64;

    public MerchantId(string value) =>
        Value = string.IsNullOrWhiteSpace(value) || value.Length > MaxLength || value.Contains(':')
            ? throw new DomainException($"A merchant id must be 1 to {MaxLength} characters without ':', not '{value}'.")
            : value;

    public string Value { get; }

    public override string ToString() => Value;
}
