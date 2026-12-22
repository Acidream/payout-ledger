using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

/// <summary>
/// Where merchants, payments, payouts, chargebacks and the ledger are kept. Implemented in Infrastructure;
/// the application only knows this interface.
///
/// Concurrency, the two rules every implementation must keep:
/// <list type="bullet">
/// <item><b>Balances are locked (pessimistic).</b> <see cref="LockBalanceAsync"/> locks the balance
/// until the unit ends, so no other unit can change it in between. Any decision made from a balance
/// (e.g. how much to pay out) must use it. <see cref="ReadBalanceAsync"/> takes no lock and is only
/// for showing a balance.</item>
/// <item><b>Payments, payouts and chargebacks are versioned (optimistic).</b> The Find methods do not
/// lock. If another unit changed the same row before this one saves, the save fails and the whole
/// unit is run again with fresh data.</item>
/// </list>
/// </summary>
public interface IPaymentsStore
{
    /// <summary>
    /// Runs <paramref name="work"/> as one unit: either all its changes are saved or none.
    /// Units run in parallel; when one loses a race (a changed version, a deadlock, a duplicate key)
    /// it is rolled back and <paramref name="work"/> runs again from the start. So
    /// <paramref name="work"/> must load everything it needs itself and do nothing outside the store.
    /// </summary>
    Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken);

    // Found by the id they have outside this system, which is what callers know.
    Task<Merchant?> FindMerchantAsync(ExternalId externalId, CancellationToken cancellationToken);
    Task<Payment?> FindPaymentAsync(ExternalId externalId, CancellationToken cancellationToken);
    Task<Payout?> FindPayoutAsync(ExternalId externalId, CancellationToken cancellationToken);
    Task<Chargeback?> FindChargebackAsync(ExternalId externalId, CancellationToken cancellationToken);
    Task<Adjustment?> FindAdjustmentAsync(ExternalId externalId, CancellationToken cancellationToken);

    // By the database's own id, as another row refers to it.
    Task<Merchant?> FindMerchantByIdAsync(long id, CancellationToken cancellationToken);
    Task<Payment?> FindPaymentByIdAsync(long id, CancellationToken cancellationToken);
    /// <summary>The entry already posted for this operation on this row, if any.</summary>
    Task<JournalEntry?> FindEntryAsync(EntrySource source, CancellationToken cancellationToken);

    /// <summary>
    /// The account's balance row, <b>locked until the unit ends</b>: other units that lock it wait.
    /// Created at zero if the account has none yet. Only call it inside <see cref="InTransactionAsync{T}"/>.
    /// A unit that locks several balances locks them in ordinal order of their codes, so two units
    /// never wait for each other in a circle (a deadlock).
    /// </summary>
    Task<AccountBalance> LockBalanceAsync(Account account, CancellationToken cancellationToken);

    /// <summary>
    /// Debits minus credits, zero for an account with no postings. <b>Not locked</b>: it may change
    /// right after, so never decide a write from it; use <see cref="LockBalanceAsync"/> for that.
    /// </summary>
    Task<decimal> ReadBalanceAsync(Account account, CancellationToken cancellationToken);

    // Each Add assigns the row's database id at once, so an entry can name it before anything is saved.
    void Add(Merchant merchant);
    void Add(Payment payment);
    void Add(Payout payout);
    void Add(Chargeback chargeback);
    void Add(Adjustment adjustment);
    void Add(JournalEntry entry);

    Task<IReadOnlyList<Merchant>> ListMerchantsAsync(CancellationToken cancellationToken);

    /// <summary>Payments not settled yet whose money the processor has made available by <paramref name="now"/>.</summary>
    Task<IReadOnlyList<ExternalId>> ListPaymentsDueToSettleAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Payouts still in transit that were created before <paramref name="createdBefore"/>.</summary>
    Task<IReadOnlyList<Payout>> ListPayoutsInTransitAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken);

    Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountBalance>> ListBalancesAsync(CancellationToken cancellationToken);

    /// <summary>What the journal's postings on each account add up to: what its balance should be.</summary>
    Task<IReadOnlyDictionary<Account, decimal>> SumPostingsAsync(CancellationToken cancellationToken);

    /// <summary>The same for one account. Exact only while the account's balance is locked, as every unit locks it before posting.</summary>
    Task<decimal> SumPostingsAsync(Account account, CancellationToken cancellationToken);
}
