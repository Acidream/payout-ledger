using PayoutLedger.Domain;
using PayoutLedger.Domain.Ledger;
using PayoutLedger.Domain.Payments;

namespace PayoutLedger.Application;

public sealed class NotFoundException(string message) : Exception(message);

/// <summary>A merchant and what the platform owes them; negative when the merchant owes the platform.</summary>
public sealed record MerchantBalances(Merchant Merchant, decimal Pending, decimal Available);

/// <summary>An account whose stored balance is not what its postings add up to: a fault in the ledger itself.</summary>
public sealed record BalanceMismatch(Account Account, decimal Balance, decimal Postings);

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
///
/// Errors: <see cref="NotFoundException"/> means something referred to is not known (yet), so a
/// retry later may succeed; <see cref="DomainException"/> means a rule refuses it, so it never will.
/// </summary>
public sealed class PaymentsService(IPaymentsStore store, IPayoutInstructions outbox, FeeSchedule fees, TimeProvider clock)
{
    // Merchants

    /// <summary>
    /// Adds a merchant, known by their payment processor account. Called again with the same id, it
    /// returns the merchant as they are: <paramref name="payoutsEnabled"/> is only the first value.
    /// </summary>
    public Task<Merchant> RegisterMerchantAsync(
        string merchantId, bool payoutsEnabled, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var id = new ExternalId(merchantId);
            if (await store.FindMerchantAsync(id, ct) is { } existing)
                return existing;

            var merchant = Merchant.Register(id, payoutsEnabled);
            store.Add(merchant);
            return merchant;
        }, cancellationToken);

    /// <summary>Whether the processor lets the merchant receive money now.</summary>
    public Task<Merchant> SetPayoutsEnabledAsync(
        string merchantId, bool enabled, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var merchant = await RequireAsync(store.FindMerchantAsync, merchantId, ct);
            merchant.SetPayoutsEnabled(enabled);
            return merchant;
        }, cancellationToken);

    // Payments

    /// <summary>
    /// A sale for the merchant. <paramref name="processorFee"/> is what the payment processor keeps
    /// of it, and <paramref name="settlesOn"/> when it makes the rest available (see
    /// <see cref="SettleDuePaymentsAsync"/>). The merchant must be registered: a sale for an unknown
    /// one is refused, since every merchant is registered before they can sell.
    /// </summary>
    public Task<Payment> RecordCaptureAsync(
        string paymentId, string merchantId, decimal gross, decimal processorFee = 0, DateTimeOffset? settlesOn = null,
        CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var id = new ExternalId(paymentId);
            var merchant = await store.FindMerchantAsync(new ExternalId(merchantId), ct)
                ?? throw new DomainException($"Payment {paymentId} is for an unknown merchant {merchantId}.");
            if (await store.FindPaymentAsync(id, ct) is { } existing)
            {
                if (!existing.IsSameCapture(merchant, gross))
                    throw new DomainException($"Payment {paymentId} was already captured with other data.");
                return existing;
            }

            var payment = Payment.Capture(id, merchant, gross, fees, processorFee, settlesOn);
            store.Add(payment);
            await PostAsync(payment.CapturedEntry(), ct);
            return payment;
        }, cancellationToken);

    public Task SettleAsync(string paymentId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPaymentAsync, paymentId, ct), payment => payment.Settle(), cancellationToken);

    /// <summary>
    /// Settles every payment whose money the processor has made available by now. Returns how many.
    /// One that fails does not hold up the others: their errors are thrown together at the end.
    /// </summary>
    public async Task<int> SettleDuePaymentsAsync(CancellationToken cancellationToken = default)
    {
        var due = await store.ListPaymentsDueToSettleAsync(clock.GetUtcNow(), cancellationToken);
        var errors = new List<Exception>();
        foreach (var paymentId in due)
        {
            try
            {
                await SettleAsync(paymentId.Value, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                errors.Add(new InvalidOperationException($"Settling {paymentId} failed: {ex.Message}", ex));
            }
        }
        return errors.Count == 0
            ? due.Count
            : throw new AggregateException($"{errors.Count} of {due.Count} payments due could not be settled.", errors);
    }

    // Payouts

    /// <summary>
    /// Pays out the merchant's whole available balance: posts it to payouts in transit and leaves
    /// the processor an instruction to send it. Returns null when the processor does not let the
    /// merchant receive money now, or the balance is below the minimum, e.g. negative after a chargeback.
    /// </summary>
    public Task<Payout?> CreatePayoutAsync(
        string payoutId, string merchantId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var id = new ExternalId(payoutId);
            var merchant = await RequireAsync(store.FindMerchantAsync, merchantId, ct);
            if (await store.FindPayoutAsync(id, ct) is { } existing)
            {
                if (!existing.IsFor(merchant))
                    throw new DomainException($"Payout {payoutId} was already made to another merchant.");
                return existing;
            }

            // Locked until this unit commits: a second payout for the merchant waits here and then
            // sees the balance this one leaves, so the same money cannot be paid out twice. Locked
            // before PostAsync locks the rest, which keeps code order: merchant:… sorts before platform:….
            var available = await store.LockBalanceAsync(Accounts.MerchantAvailable(merchant.Id), ct);
            if (Payout.Create(id, merchant, available, fees, clock.GetUtcNow()) is not { } payout)
                return null;

            store.Add(payout);
            await PostAsync(payout.CreatedEntry(), ct);
            await outbox.EnqueueAsync(new PayoutInstruction(PayoutInstructionKind.Send, payoutId, merchantId, payout.Amount), ct);
            return payout;
        }, cancellationToken);

    /// <summary>
    /// The daily payout run: pays out every merchant the processor lets receive money. A payout's id
    /// is the merchant and the day, so running it again the same day pays no one twice. A merchant
    /// whose payout fails does not hold up the others: their errors are thrown together at the end.
    /// </summary>
    public async Task<IReadOnlyList<Payout>> PayOutAllMerchantsAsync(DateOnly day, CancellationToken cancellationToken = default)
    {
        var payouts = new List<Payout>();
        var errors = new List<Exception>();
        foreach (var merchant in await store.ListMerchantsAsync(cancellationToken))
        {
            if (!merchant.PayoutsEnabled)
                continue;
            try
            {
                if (await CreatePayoutAsync(Payout.DailyId(merchant, day).Value, merchant.ExternalId.Value, cancellationToken) is { } payout)
                    payouts.Add(payout);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                errors.Add(new InvalidOperationException($"Payout to {merchant.ExternalId} failed: {ex.Message}", ex));
            }
        }
        return errors.Count == 0
            ? payouts
            : throw new AggregateException($"{errors.Count} of the day's payouts failed; {payouts.Count} were made.", errors);
    }

    public Task ConfirmPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPayoutAsync, payoutId, ct), payout => payout.MarkPaid(), cancellationToken);

    /// <summary>
    /// The payout did not reach the merchant's bank, even if it was confirmed as paid before: a bank
    /// can send money back days later. The money is back with the processor on the merchant's side,
    /// so this only leaves an instruction to take it back; once that is done,
    /// <see cref="FailPayoutAsync"/> returns it to the merchant's available balance.
    /// </summary>
    public Task ReportPayoutFailedAsync(string payoutId, CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var payout = await RequireAsync(store.FindPayoutAsync, payoutId, ct);
            var merchant = await store.FindMerchantByIdAsync(payout.MerchantId, ct)
                ?? throw new NotFoundException($"Unknown merchant #{payout.MerchantId}.");
            await outbox.EnqueueAsync(new PayoutInstruction(PayoutInstructionKind.Return, payoutId, merchant.ExternalId.Value, payout.Amount), ct);
            return payout;
        }, cancellationToken);

    /// <summary>
    /// The payout's money is back with the platform: it returns to the merchant's available balance,
    /// from payouts in transit, or from cash if the payout was confirmed as paid before.
    /// </summary>
    public Task FailPayoutAsync(string payoutId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindPayoutAsync, payoutId, ct), payout => payout.MarkFailed(), cancellationToken);

    // Chargebacks

    /// <param name="processorFee">What the payment processor charged the platform for the dispute.</param>
    public Task<Chargeback> OpenChargebackAsync(
        string chargebackId, string paymentId, decimal amount, decimal processorFee = 0,
        CancellationToken cancellationToken = default) =>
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

            var chargeback = Chargeback.Open(id, payment, amount, fees, processorFee);
            store.Add(chargeback);
            await PostAsync(chargeback.OpenedEntry(payment), ct);
            return chargeback;
        }, cancellationToken);

    /// <param name="processorFeeReturned">The part of its dispute fee the payment processor gave back.</param>
    public Task WinChargebackAsync(
        string chargebackId, decimal processorFeeReturned = 0, CancellationToken cancellationToken = default) =>
        ChangeAsync(async ct =>
            {
                var chargeback = await RequireAsync(store.FindChargebackAsync, chargebackId, ct);
                var payment = await store.FindPaymentByIdAsync(chargeback.PaymentId, ct)
                    ?? throw new NotFoundException($"Unknown payment #{chargeback.PaymentId}.");
                return (Chargeback: chargeback, Payment: payment);
            },
            disputed => disputed.Chargeback.Win(disputed.Payment, processorFeeReturned), cancellationToken);

    /// <summary>Lost: the money was already taken when it opened, so nothing is posted.</summary>
    public Task LoseChargebackAsync(string chargebackId, CancellationToken cancellationToken = default) =>
        ChangeAsync(ct => RequireAsync(store.FindChargebackAsync, chargebackId, ct),
            EntryToPost? (chargeback) =>
            {
                chargeback.Lose();
                return null;
            }, cancellationToken);

    // Corrections

    /// <summary>
    /// Posts a correction by hand: <paramref name="amount"/> from the credited account to the debited
    /// one. An account is one of <see cref="Accounts.Platform"/> by its code, e.g. platform:cash, or a
    /// merchant's as their id and "pending" or "available", e.g. acct_123:available.
    /// </summary>
    /// <param name="adjustmentId">Chosen by the person: the same one again posts nothing more.</param>
    public Task<Adjustment> RecordAdjustmentAsync(
        string adjustmentId, string debitAccount, string creditAccount, decimal amount, string reason,
        CancellationToken cancellationToken = default) =>
        store.InTransactionAsync(async ct =>
        {
            var id = new ExternalId(adjustmentId);
            var adjustment = Adjustment.Record(id,
                await RequireAccountAsync(debitAccount, ct), await RequireAccountAsync(creditAccount, ct), amount, reason, clock.GetUtcNow());
            if (await store.FindAdjustmentAsync(id, ct) is { } existing)
            {
                if (!existing.IsSameAs(adjustment))
                    throw new DomainException($"Adjustment {adjustmentId} was already posted with other data.");
                return existing;
            }

            store.Add(adjustment);
            await PostAsync(adjustment.Entry(), ct);
            return adjustment;
        }, cancellationToken);

    // Reads

    public Task<Merchant> GetMerchantAsync(string merchantId, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindMerchantAsync, merchantId, cancellationToken);

    public Task<IReadOnlyList<Merchant>> GetMerchantsAsync(CancellationToken cancellationToken = default) =>
        store.ListMerchantsAsync(cancellationToken);

    /// <summary>Every merchant with their balances, read one after another. Not locked: for showing only.</summary>
    public async Task<IReadOnlyList<MerchantBalances>> GetMerchantBalancesAsync(CancellationToken cancellationToken = default)
    {
        var balances = new List<MerchantBalances>();
        foreach (var merchant in await store.ListMerchantsAsync(cancellationToken))
            balances.Add(new MerchantBalances(merchant,
                await ReadOwedToMerchantAsync(Accounts.MerchantPending(merchant.Id), cancellationToken),
                await ReadOwedToMerchantAsync(Accounts.MerchantAvailable(merchant.Id), cancellationToken)));
        return balances;
    }

    /// <summary>What the platform owes the merchant now; negative when the merchant owes the platform.</summary>
    public async Task<decimal> GetAvailableBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        await ReadOwedToMerchantAsync(Accounts.MerchantAvailable((await GetMerchantAsync(merchantId, cancellationToken)).Id), cancellationToken);

    public async Task<decimal> GetPendingBalanceAsync(string merchantId, CancellationToken cancellationToken = default) =>
        await ReadOwedToMerchantAsync(Accounts.MerchantPending((await GetMerchantAsync(merchantId, cancellationToken)).Id), cancellationToken);

    /// <summary>Debits minus credits of any account, zero if it has none. Not locked: for showing and comparing only.</summary>
    public Task<decimal> GetLedgerBalanceAsync(Account account, CancellationToken cancellationToken = default) =>
        store.ReadBalanceAsync(account, cancellationToken);

    public Task<Payment> GetPaymentAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPaymentAsync, id, cancellationToken);

    public Task<Payout> GetPayoutAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindPayoutAsync, id, cancellationToken);

    public Task<Chargeback> GetChargebackAsync(string id, CancellationToken cancellationToken = default) =>
        RequireAsync(store.FindChargebackAsync, id, cancellationToken);

    /// <summary>Payouts still in transit that were created before <paramref name="createdBefore"/>.</summary>
    public Task<IReadOnlyList<Payout>> GetPayoutsInTransitAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken = default) =>
        store.ListPayoutsInTransitAsync(createdBefore, cancellationToken);

    public Task<IReadOnlyList<JournalEntry>> GetJournalAsync(CancellationToken cancellationToken = default) =>
        store.ListEntriesAsync(cancellationToken);

    public Task<IReadOnlyList<AccountBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
        store.ListBalancesAsync(cancellationToken);

    /// <summary>All balances sum to zero. Always true if every entry balanced; a cheap sanity check.</summary>
    public async Task<bool> IsLedgerInBalanceAsync(CancellationToken cancellationToken = default) =>
        (await store.ListBalancesAsync(cancellationToken)).Sum(b => b.Balance) == 0;

    /// <summary>
    /// Accounts whose stored balance is not the sum of their postings; none unless the ledger has a
    /// bug or was changed by hand. The first look takes no lock, so what it finds may only be a unit
    /// committing in between: each is looked at again with its balance locked.
    /// </summary>
    public async Task<IReadOnlyList<BalanceMismatch>> FindBalanceMismatchesAsync(CancellationToken cancellationToken = default)
    {
        var balances = (await store.ListBalancesAsync(cancellationToken)).ToDictionary(b => b.Account, b => b.Balance);
        var sums = await store.SumPostingsAsync(cancellationToken);
        var suspects = balances.Keys.Union(sums.Keys)
            .Where(a => balances.GetValueOrDefault(a) != sums.GetValueOrDefault(a))
            .OrderBy(a => a.Code, StringComparer.Ordinal);

        var mismatches = new List<BalanceMismatch>();
        foreach (var account in suspects)
        {
            var found = await store.InTransactionAsync(async ct =>
            {
                var balance = await store.LockBalanceAsync(account, ct);
                return new BalanceMismatch(account, balance.Balance, await store.SumPostingsAsync(account, ct));
            }, cancellationToken);
            if (found.Balance != found.Postings)
                mismatches.Add(found);
        }
        return mismatches;
    }

    /// <summary>The account a person named (see <see cref="RecordAdjustmentAsync"/>).</summary>
    private async Task<Account> RequireAccountAsync(string name, CancellationToken ct)
    {
        if (Accounts.Platform.FirstOrDefault(a => a.Code == name) is { } account)
            return account;

        if (name.Split(':') is not [var merchantId, ("pending" or "available") and var kind])
            throw new DomainException(
                $"There is no account {name}: use one of {string.Join(", ", Accounts.Platform)}, or <merchant>:pending or <merchant>:available.");
        var merchant = await RequireAsync(store.FindMerchantAsync, merchantId, ct);
        return kind == "pending" ? Accounts.MerchantPending(merchant.Id) : Accounts.MerchantAvailable(merchant.Id);
    }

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

    /// <summary>Finds a merchant, payment, payout or chargeback by the id callers know it by, or throws <see cref="NotFoundException"/>.</summary>
    private static async Task<T> RequireAsync<T>(
        Func<ExternalId, CancellationToken, Task<T?>> find, string id, CancellationToken ct) where T : ExternallyIdentified =>
        await find(new ExternalId(id), ct) ?? throw new NotFoundException($"Unknown {typeof(T).Name.ToLowerInvariant()} {id}.");
}
