using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

public sealed class NotFoundException(string message) : Exception(message);

/// <summary>
/// The use cases. Each one runs in a single transaction and is safe to call again with the same
/// id, because webhooks and jobs get retried; called again with the same id but other data, it is
/// refused. The rules live in the domain entities; this class loads them, calls them, and writes
/// the entries they return to the ledger.
///
/// Concurrency (see <see cref="IPaymentsStore"/>): every balance a use case changes or decides on is
/// taken with <see cref="IPaymentsStore.LockBalanceAsync"/>, in ordinal order of account codes.
/// Payments, payouts and chargebacks are checked at save instead: if two use cases change the same
/// one at once (confirm and fail of one payout, two chargebacks on one payment), the loser runs
/// again, sees the winner's change, and its domain rule then refuses it or finds nothing left to do.
/// </summary>
public sealed class PaymentsService(IPaymentsStore store, FeeSchedule fees, TimeProvider clock)
{
    public Task<Payment> RecordCaptureAsync(
        string paymentId, string merchantId, decimal gross, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var (id, merchant) = (new ExternalId(paymentId), new MerchantId(merchantId));
            if (await store.FindPaymentAsync(id, ct) is { } existing)
            {
                if (!existing.IsSameCapture(merchant, gross))
                    throw new DomainException($"Payment {paymentId} was already captured with other data.");
                return existing;
            }

            var payment = Payment.Capture(id, merchant, gross, fees);
            store.Add(payment);
            await PostAsync(payment.CapturedEntry(), ct);
            return payment;
        }, cancellationToken);

    public Task SettleAsync(string paymentId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPaymentAsync, paymentId, ct), payment => payment.Settle(), cancellationToken);

    /// <summary>
    /// Pays out the merchant's whole available balance. Returns null when it is below the
    /// minimum, e.g. negative after a chargeback.
    /// </summary>
    public Task<Payout?> CreatePayoutAsync(
        string payoutId, string merchantId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var (id, merchant) = (new ExternalId(payoutId), new MerchantId(merchantId));
            if (await store.FindPayoutAsync(id, ct) is { } existing)
            {
                if (!existing.IsFor(merchant))
                    throw new DomainException($"Payout {payoutId} was already made to another merchant.");
                return existing;
            }

            // Locked until this unit commits: a second payout for the merchant waits here and then
            // sees the balance this one leaves, so the same money cannot be paid out twice. Locked
            // before PostAsync locks the rest, which keeps code order: merchant:… sorts before platform:….
            var available = await store.LockBalanceAsync(Accounts.MerchantAvailable(merchant), ct);
            if (Payout.Create(id, merchant, available, fees) is not { } payout)
                return null;

            store.Add(payout);
            await PostAsync(payout.CreatedEntry(), ct);
            return payout;
        }, cancellationToken);

    public Task ConfirmPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPayoutAsync, payoutId, ct), payout => payout.MarkPaid(), cancellationToken);

    public Task FailPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPayoutAsync, payoutId, ct), payout => payout.MarkFailed(), cancellationToken);

    public Task<Chargeback> OpenChargebackAsync(
        string chargebackId, string paymentId, decimal amount, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var id = new ExternalId(chargebackId);
            var payment = await RequireAsync(store.FindPaymentAsync, paymentId, ct);
            if (await store.FindChargebackAsync(id, ct) is { } existing)
            {
                if (!existing.IsSameDispute(payment, amount))
                    throw new DomainException($"Chargeback {chargebackId} was already opened with other data.");
                return existing;
            }

            var chargeback = Chargeback.Open(id, payment, amount, fees);
            store.Add(chargeback);
            await PostAsync(chargeback.OpenedEntry(payment), ct);
            return chargeback;
        }, cancellationToken);

    public Task WinChargebackAsync(string chargebackId, CancellationToken cancellationToken = default) =>
        ChangeAsync(async ct =>
            {
                var chargeback = await RequireAsync(store.FindChargebackAsync, chargebackId, ct);
                var payment = await store.FindPaymentByIdAsync(chargeback.PaymentId, ct)
                    ?? throw new NotFoundException($"Unknown payment #{chargeback.PaymentId}.");
                return (Chargeback: chargeback, Payment: payment);
            },
            disputed => disputed.Chargeback.Win(disputed.Payment), cancellationToken);

    /// <summary>Lost: the money was already taken when it opened, so nothing is posted.</summary>
    public Task LoseChargebackAsync(string chargebackId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindChargebackAsync, chargebackId, ct),
            EntryToPost? (chargeback) =>
            {
                chargeback.Lose();
                return null;
            }, cancellationToken);

    // Reads

    /// <summary>What the platform owes the merchant now; negative when the merchant owes the platform.</summary>
    public Task<decimal> GetAvailableBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        ReadOwedToMerchantAsync(Accounts.MerchantAvailable(new MerchantId(merchantId)), cancellationToken);

    public Task<decimal> GetPendingBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        ReadOwedToMerchantAsync(Accounts.MerchantPending(new MerchantId(merchantId)), cancellationToken);

    public Task<Payment> GetPaymentAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPaymentAsync, id, cancellationToken);

    public Task<Payout> GetPayoutAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPayoutAsync, id, cancellationToken);

    public Task<Chargeback> GetChargebackAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindChargebackAsync, id, cancellationToken);

    public Task<IReadOnlyList<JournalEntry>> GetJournalAsync(CancellationToken cancellationToken = default) =>
        store.ListEntriesAsync(cancellationToken);

    public Task<IReadOnlyList<AccountBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
        store.ListBalancesAsync(cancellationToken);

    /// <summary>All balances sum to zero. Always true if every entry balanced; a cheap sanity check.</summary>
    public async Task<bool> IsLedgerInBalanceAsync(CancellationToken cancellationToken = default) =>
        (await store.ListBalancesAsync(cancellationToken)).Sum(b => b.Balance) == 0;

    private async Task<decimal> ReadOwedToMerchantAsync(Account account, CancellationToken cancellationToken) =>
        Accounts.OwedToMerchant(await store.ReadBalanceAsync(account, cancellationToken));

    /// <summary>
    /// One unit that loads what a use case changes, changes it, and posts the entry the change
    /// returns. A change returns none when it was made already (a retry), so nothing is posted twice.
    /// </summary>
    private Task<T> ChangeAsync<T>(
        Func<CancellationToken, Task<T>> load, Func<T, EntryToPost?> change, CancellationToken cancellationToken) =>
        store.InTransactionAsync(async ct =>
        {
            var loaded = await load(ct);
            if (change(loaded) is { } entry)
                await PostAsync(entry, ct);
            return loaded;
        }, cancellationToken);

    /// <summary>
    /// Writes one entry and updates the balances. Posting again for the same source with the same
    /// postings does nothing; the same source with other postings is an error.
    /// </summary>
    private async Task PostAsync(EntryToPost toPost, CancellationToken ct)
    {
        var entry = JournalEntry.Create(toPost, clock.GetUtcNow());

        if (await store.FindEntryAsync(toPost.Source, ct) is { } existing)
        {
            if (!existing.HasSamePostings(toPost.Postings))
                throw new DomainException($"{toPost.Source} was already posted with different postings.");
            return;
        }

        store.Add(entry);
        // In ordinal order of account codes, like every unit, so no two units wait for each other in a circle.
        foreach (var posting in toPost.Postings.OrderBy(p => p.Account.Code, StringComparer.Ordinal))
            (await store.LockBalanceAsync(posting.Account, ct)).Apply(posting);
    }

    /// <summary>Finds a payment, payout or chargeback by the id callers know it by, or throws <see cref="NotFoundException"/>.</summary>
    private static async Task<T> RequireAsync<T>(
        Func<ExternalId, CancellationToken, Task<T?>> find, string id, CancellationToken ct) where T : ExternallyIdentified =>
        await find(new ExternalId(id), ct) ?? throw new NotFoundException($"Unknown {typeof(T).Name.ToLowerInvariant()} {id}.");
}
