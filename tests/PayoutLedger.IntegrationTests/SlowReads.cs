using Microsoft.Extensions.DependencyInjection;
using PayoutLedger.Application;
using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.IntegrationTests;

/// <summary>
/// Wraps the real store and pauses after every read a use case decides on (a locked balance, a
/// payment, payout or chargeback). Use cases started together then all read before any of them
/// saves, so a race that is only possible in production becomes certain in a test.
/// </summary>
internal sealed class SlowReads(IPaymentsStore inner, TimeSpan pause) : IPaymentsStore
{
    public static void Decorate(IServiceCollection services, TimeSpan pause)
    {
        var real = services.Single(d => d.ServiceType == typeof(IPaymentsStore));
        var realType = real.ImplementationType!;
        services.Remove(real);
        services.Add(new ServiceDescriptor(realType, realType, real.Lifetime));
        services.Add(new ServiceDescriptor(typeof(IPaymentsStore),
            sp => new SlowReads((IPaymentsStore)sp.GetRequiredService(realType), pause), real.Lifetime));
    }

    private async Task<T> Slow<T>(Task<T> read, CancellationToken cancellationToken)
    {
        var result = await read;
        await Task.Delay(pause, cancellationToken);
        return result;
    }

    public Task<AccountBalance> LockBalanceAsync(Account account, CancellationToken cancellationToken) =>
        Slow(inner.LockBalanceAsync(account, cancellationToken), cancellationToken);
    public Task<Merchant?> FindMerchantAsync(ExternalId id, CancellationToken cancellationToken) =>
        Slow(inner.FindMerchantAsync(id, cancellationToken), cancellationToken);
    public Task<Payment?> FindPaymentAsync(ExternalId id, CancellationToken cancellationToken) =>
        Slow(inner.FindPaymentAsync(id, cancellationToken), cancellationToken);
    public Task<Payout?> FindPayoutAsync(ExternalId id, CancellationToken cancellationToken) =>
        Slow(inner.FindPayoutAsync(id, cancellationToken), cancellationToken);
    public Task<Chargeback?> FindChargebackAsync(ExternalId id, CancellationToken cancellationToken) =>
        Slow(inner.FindChargebackAsync(id, cancellationToken), cancellationToken);
    public Task<Adjustment?> FindAdjustmentAsync(ExternalId id, CancellationToken cancellationToken) =>
        Slow(inner.FindAdjustmentAsync(id, cancellationToken), cancellationToken);
    public Task<Payment?> FindPaymentByIdAsync(long id, CancellationToken cancellationToken) =>
        Slow(inner.FindPaymentByIdAsync(id, cancellationToken), cancellationToken);

    public Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken) =>
        inner.InTransactionAsync(work, cancellationToken);
    public Task<decimal> ReadBalanceAsync(Account account, CancellationToken cancellationToken) => inner.ReadBalanceAsync(account, cancellationToken);
    public Task<JournalEntry?> FindEntryAsync(EntrySource source, CancellationToken cancellationToken) => inner.FindEntryAsync(source, cancellationToken);
    public Task<Merchant?> FindMerchantByIdAsync(long id, CancellationToken cancellationToken) => inner.FindMerchantByIdAsync(id, cancellationToken);
    public Task<IReadOnlyList<Merchant>> ListMerchantsAsync(CancellationToken cancellationToken) => inner.ListMerchantsAsync(cancellationToken);
    public Task<IReadOnlyList<ExternalId>> ListPaymentsDueToSettleAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        inner.ListPaymentsDueToSettleAsync(now, cancellationToken);
    public Task<IReadOnlyList<Payout>> ListPayoutsInTransitAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken) =>
        inner.ListPayoutsInTransitAsync(createdBefore, cancellationToken);
    public void Add(Merchant merchant) => inner.Add(merchant);
    public void Add(Payment payment) => inner.Add(payment);
    public void Add(Payout payout) => inner.Add(payout);
    public void Add(Chargeback chargeback) => inner.Add(chargeback);
    public void Add(Adjustment adjustment) => inner.Add(adjustment);
    public void Add(JournalEntry entry) => inner.Add(entry);
    public Task<IReadOnlyList<JournalEntry>> ListEntriesAsync(CancellationToken cancellationToken) => inner.ListEntriesAsync(cancellationToken);
    public Task<IReadOnlyDictionary<Account, decimal>> SumPostingsAsync(CancellationToken cancellationToken) => inner.SumPostingsAsync(cancellationToken);
    public Task<decimal> SumPostingsAsync(Account account, CancellationToken cancellationToken) => inner.SumPostingsAsync(account, cancellationToken);
    public Task<IReadOnlyList<AccountBalance>> ListBalancesAsync(CancellationToken cancellationToken) => inner.ListBalancesAsync(cancellationToken);
}
