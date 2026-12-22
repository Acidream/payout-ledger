using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Infrastructure.Persistence;

internal sealed class EfPaymentsStore(PaymentsDbContext db) : IPaymentsStore
{
    private const int MaxAttempts = 5;

    public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        // Read committed, plus the two rules of IPaymentsStore:
        // - Balances: LockBalanceAsync holds the row until commit, so a second payout waits and then
        //   reads the new balance instead of paying the same money twice.
        // - Payments, payouts, chargebacks: not locked, but versioned. Confirm and fail of the same
        //   payout can both read "in transit"; whichever saves second finds the version changed.
        //
        // The loser of any race (changed version, deadlock, the same webhook inserting the same
        // payment twice) is rolled back and runs again. On the second run it reads what the winner
        // wrote: the one-entry-per-operation checks make it a no-op, or a domain rule refuses it.
        for (var attempt = 1; ; attempt++)
        {
            // Every unit reads afresh. A row left tracked by an earlier unit of the same scope (the settle
            // and payout jobs run many) is stale, and a balance among them is no longer locked: deciding
            // from it, and saving it, would undo what other units posted in between.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var result = await work(cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsLostRace(ex))
            {
                db.ChangeTracker.Clear();
                await Task.Delay(Random.Shared.Next(5, 20 * attempt), cancellationToken);
            }
            catch
            {
                db.ChangeTracker.Clear(); // drop half-done changes so the context can be used again
                throw;
            }
        }
    }

    /// <summary>Looks at every inner exception: EF Core wraps an error once in a query, and twice in a save.</summary>
    private static bool IsLostRace(Exception? ex) =>
        ex is not null && (ex
            is DbUpdateConcurrencyException // a versioned row changed since this unit read it
            or SqlException
            {
                Number: 1205 // chosen as deadlock victim
                    or 2601 or 2627 // duplicate key in a unique index / primary key
            } || IsLostRace(ex.InnerException));

    public Task<Merchant?> FindMerchantAsync(ExternalId externalId, CancellationToken cancellationToken) =>
        db.Merchants.SingleOrDefaultAsync(m => m.ExternalId == externalId, cancellationToken);

    public Task<Merchant?> FindMerchantByIdAsync(long id, CancellationToken cancellationToken) =>
        db.Merchants.FindAsync([id], cancellationToken).AsTask();

    public Task<Payment?> FindPaymentAsync(ExternalId externalId, CancellationToken cancellationToken) =>
        db.Payments.SingleOrDefaultAsync(p => p.ExternalId == externalId, cancellationToken);

    public Task<Payout?> FindPayoutAsync(ExternalId externalId, CancellationToken cancellationToken) =>
        db.Payouts.SingleOrDefaultAsync(p => p.ExternalId == externalId, cancellationToken);

    public Task<Chargeback?> FindChargebackAsync(ExternalId externalId, CancellationToken cancellationToken) =>
        db.Chargebacks.SingleOrDefaultAsync(c => c.ExternalId == externalId, cancellationToken);

    public Task<Adjustment?> FindAdjustmentAsync(ExternalId externalId, CancellationToken cancellationToken) =>
        db.Adjustments.SingleOrDefaultAsync(a => a.ExternalId == externalId, cancellationToken);

    public Task<Payment?> FindPaymentByIdAsync(long id, CancellationToken cancellationToken) =>
        db.Payments.FindAsync([id], cancellationToken).AsTask();

    public Task<JournalEntry?> FindEntryAsync(EntrySource source, CancellationToken cancellationToken) =>
        db.JournalEntries.FirstOrDefaultAsync(e =>
            e.OperationType == source.OperationType
            && e.PaymentId == source.PaymentId
            && e.PayoutId == source.PayoutId
            && e.ChargebackId == source.ChargebackId
            && e.AdjustmentId == source.AdjustmentId, cancellationToken);

    // UPDLOCK: no other unit can lock (and so update) the row until this transaction ends.
    // HOLDLOCK: the same for a row that does not exist yet, so two units cannot both create it.
    // A row this unit already locked (maybe changed and not saved yet) is used as it is.
    public async Task<AccountBalance> LockBalanceAsync(Account account, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("LockBalanceAsync needs a transaction: call it inside InTransactionAsync.");

        var balance = db.AccountBalances.Local.FirstOrDefault(b => b.Account == account)
            ?? await db.AccountBalances
                .FromSql($"SELECT * FROM AccountBalances WITH (UPDLOCK, HOLDLOCK) WHERE Account = {account.Code}")
                .SingleOrDefaultAsync(cancellationToken);
        if (balance is not null)
            return balance;

        balance = new AccountBalance(account);
        db.AccountBalances.Add(balance);
        return balance;
    }

    public async Task<decimal> ReadBalanceAsync(Account account, CancellationToken cancellationToken) =>
        await db.AccountBalances.AsNoTracking()
            .Where(b => b.Account == account)
            .Select(b => (decimal?)b.Balance)
            .SingleOrDefaultAsync(cancellationToken) ?? 0m;

    public void Add(Merchant merchant) => db.Merchants.Add(merchant);
    public void Add(Payment payment) => db.Payments.Add(payment);
    public void Add(Payout payout) => db.Payouts.Add(payout);
    public void Add(Chargeback chargeback) => db.Chargebacks.Add(chargeback);
    public void Add(Adjustment adjustment) => db.Adjustments.Add(adjustment);
    public void Add(JournalEntry entry) => db.JournalEntries.Add(entry);

    public async Task<IReadOnlyList<Merchant>> ListMerchantsAsync(CancellationToken cancellationToken) =>
        await db.Merchants.AsNoTracking().OrderBy(m => m.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ExternalId>> ListPaymentsDueToSettleAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Payments.AsNoTracking()
            .Where(p => !p.Settled && p.SettlesOn <= now)
            .OrderBy(p => p.SettlesOn)
            .Select(p => p.ExternalId)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Payout>> ListPayoutsInTransitAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken) =>
        await db.Payouts.AsNoTracking()
            .Where(p => p.Status == PayoutStatus.InTransit && p.CreatedAt < createdBefore)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(CancellationToken cancellationToken) =>
        await db.JournalEntries.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Account, decimal>> SumPostingsAsync(CancellationToken cancellationToken) =>
        await db.JournalEntries.AsNoTracking()
            .SelectMany(e => e.Postings)
            .GroupBy(p => p.Account)
            .Select(g => new { Account = g.Key, Sum = g.Sum(p => p.Amount) })
            .ToDictionaryAsync(a => a.Account, a => a.Sum, cancellationToken);

    public async Task<decimal> SumPostingsAsync(Account account, CancellationToken cancellationToken) =>
        await db.JournalEntries.AsNoTracking()
            .SelectMany(e => e.Postings)
            .Where(p => p.Account == account)
            .SumAsync(p => p.Amount, cancellationToken);

    public async Task<IReadOnlyList<AccountBalance>> ListBalancesAsync(CancellationToken cancellationToken) =>
        (await db.AccountBalances.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(b => b.Account.Code, StringComparer.Ordinal)
            .ToList();
}
