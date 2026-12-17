namespace PayoutLedger.Domain;

/// <summary>A business rule was broken, e.g. an unbalanced entry or a payout paid after it failed.</summary>
public sealed class DomainException(string message) : Exception(message);
