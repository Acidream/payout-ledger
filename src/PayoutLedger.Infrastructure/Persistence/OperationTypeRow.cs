using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Infrastructure.Persistence;

/// <summary>
/// A row of the OperationTypes lookup table, which names each <see cref="OperationType"/> so the
/// journal can be read in SQL. Seeded from the enum; the domain never loads it.
/// </summary>
internal sealed class OperationTypeRow
{
    public OperationType Id { get; init; }
    public required string Name { get; init; }
}
