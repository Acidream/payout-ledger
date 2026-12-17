using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

public sealed class NotFoundException(string message) : Exception(message);

/// <summary>
/// The use cases. Each one runs in a single transaction and is safe to call again with the same
/// id, because webhooks and jobs get retried. The rules live in the domain entities; this class
/// loads them, calls them, and writes the postings they return to the ledger.
///
/// Concurrency (see <see cref="IPaymentsStore"/>): every balance a use case changes or decides on is
/// taken with <see cref="IPaymentsStore.LockBalanceAsync"/>. Payments, payouts and chargebacks are
/// checked at save instead: if two use cases change the same one at once (confirm and fail of one
/// payout, two chargebacks on one payment), the loser runs again, sees the winner's change, and its
/// domain rule then refuses it or finds nothing left to do.
/// </summary>
public sealed class PaymentsService(IPaymentsStore store, FeeSchedule fees, TimeProvider clock)
{
    public Task<Payment> RecordCaptureAsync(
        string paymentId, string merchantId, decimal gross, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            if (await store.FindPaymentAsync(paymentId, ct) is { } existing)
            {
                if (!existing.IsSameCapture(merchantId, gross))
                    throw new DomainException($"Payment {paymentId} was already captured with other data.");
                return existing;
            }

            var payment = Payment.Capture(paymentId, merchantId, gross, fees);
            store.Add(payment);
            await PostAsync(EntrySource.Capture(payment.Id), $"Capture {paymentId} for {merchantId}",
                payment.CapturePostings(), ct);
            return payment;
        }, cancellationToken);

    public Task SettleAsync(string paymentId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var payment = await RequireAsync(store.FindPaymentAsync(paymentId, ct), "payment", paymentId);
            if (payment.Settle())
                await PostAsync(EntrySource.Settle(payment.Id), $"Settle {paymentId}", payment.SettlePostings(), ct);
            return payment;
        }, cancellationToken);

    /// <summary>
    /// Pays out the merchant's whole available balance. Returns null when it is below the
    /// minimum, e.g. negative after a chargeback.
    /// </summary>
    public Task<Payout?> CreatePayoutAsync(
        string payoutId, string merchantId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            if (await store.FindPayoutAsync(payoutId, ct) is { } existing)
                return existing;

            // Locked until this unit commits: a second payout for the merchant waits here and then
            // sees the balance this one leaves, so the same money cannot be paid out twice.
            var balance = await store.LockBalanceAsync(Accounts.MerchantAvailable(merchantId), ct);
            var available = -balance.Balance;
            var payout = Payout.Create(payoutId, merchantId, available, fees);
            if (payout is null)
                return null;

            store.Add(payout);
            await PostAsync(EntrySource.Payout(payout.Id), $"Payout {payoutId} to {merchantId}", payout.CreatedPostings(), ct);
            return payout;
        }, cancellationToken);

    public Task ConfirmPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var payout = await RequireAsync(store.FindPayoutAsync(payoutId, ct), "payout", payoutId);
            if (payout.MarkPaid())
                await PostAsync(EntrySource.PayoutPaid(payout.Id), $"Payout {payoutId} paid", payout.PaidPostings(), ct);
            return payout;
        }, cancellationToken);

    public Task FailPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var payout = await RequireAsync(store.FindPayoutAsync(payoutId, ct), "payout", payoutId);
            if (payout.MarkFailed())
                await PostAsync(EntrySource.PayoutFailed(payout.Id), $"Payout {payoutId} failed, funds returned",
                    payout.FailedPostings(), ct);
            return payout;
        }, cancellationToken);

    public Task<Chargeback> OpenChargebackAsync(
        string chargebackId, string paymentId, decimal amount, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            if (await store.FindChargebackAsync(chargebackId, ct) is { } existing)
                return existing;

            var payment = await RequireAsync(store.FindPaymentAsync(paymentId, ct), "payment", paymentId);
            var chargeback = Chargeback.Open(chargebackId, payment, amount, fees);
            store.Add(chargeback);
            await PostAsync(EntrySource.ChargebackOpened(chargeback.Id, payment.Id), $"Chargeback {chargebackId} on {paymentId}",
                chargeback.OpenedPostings(), ct);
            return chargeback;
        }, cancellationToken);

    public Task WinChargebackAsync(string chargebackId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var chargeback = await RequireAsync(store.FindChargebackAsync(chargebackId, ct), "chargeback", chargebackId);
            var payment = await RequireAsync(store.FindPaymentByIdAsync(chargeback.PaymentId, ct), "payment", $"#{chargeback.PaymentId}");
            if (chargeback.Win(payment))
                await PostAsync(EntrySource.ChargebackWon(chargeback.Id, chargeback.PaymentId), $"Chargeback {chargebackId} won",
                    chargeback.WonPostings(), ct);
            return chargeback;
        }, cancellationToken);

    public Task LoseChargebackAsync(string chargebackId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var chargeback = await RequireAsync(store.FindChargebackAsync(chargebackId, ct), "chargeback", chargebackId);
            chargeback.Lose();
            return chargeback;
        }, cancellationToken);

    // Reads

    /// <summary>What the platform owes the merchant now; negative when the merchant owes the platform.</summary>
    public async Task<decimal> GetAvailableBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        -await store.ReadBalanceAsync(Accounts.MerchantAvailable(merchantId), cancellationToken);

    public async Task<decimal> GetPendingBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        -await store.ReadBalanceAsync(Accounts.MerchantPending(merchantId), cancellationToken);

    public Task<Payment> GetPaymentAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPaymentAsync(id, cancellationToken), "payment", id);

    public Task<Payout> GetPayoutAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPayoutAsync(id, cancellationToken), "payout", id);

    public Task<Chargeback> GetChargebackAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindChargebackAsync(id, cancellationToken), "chargeback", id);

    public Task<IReadOnlyList<JournalEntry>> GetJournalAsync(CancellationToken cancellationToken = default) =>
        store.ListEntriesAsync(cancellationToken);

    public Task<IReadOnlyList<AccountBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
        store.ListBalancesAsync(cancellationToken);

    /// <summary>All balances sum to zero. Always true if every entry balanced; a cheap sanity check.</summary>
    public async Task<bool> IsLedgerInBalanceAsync(CancellationToken cancellationToken = default) =>
        (await store.ListBalancesAsync(cancellationToken)).Sum(b => b.Balance) == 0;

    /// <summary>
    /// Writes one entry and updates the balances. Posting again with the same key and postings
    /// does nothing; the same key with other postings is an error.
    /// </summary>
    private async Task PostAsync(EntrySource source, string description, Posting[] postings, CancellationToken ct)
    {
        var entry = JournalEntry.Create(source, description, clock.GetUtcNow(), postings);

        if (await store.FindEntryAsync(source, ct) is { } existing)
        {
            if (!existing.HasSamePostings(postings))
                throw new DomainException($"{source} was already posted with different postings.");
            return;
        }

        store.Add(entry);
        foreach (var posting in postings)
            (await store.LockBalanceAsync(posting.Account, ct)).Apply(posting);
    }

    private static async Task<T> RequireAsync<T>(Task<T?> find, string kind, string id) where T : class =>
        await find ?? throw new NotFoundException($"Unknown {kind} {id}.");
}
