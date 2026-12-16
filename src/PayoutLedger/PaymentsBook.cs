namespace PayoutLedger;

public sealed record FeeSchedule(decimal Percent, decimal FixedFee, decimal ChargebackFee, decimal MinimumPayout)
{
    /// <summary>2.9% + 0.30 per payment, 15.00 per chargeback, payouts from 1.00.</summary>
    public static FeeSchedule Default { get; } = new(0.029m, 0.30m, 15.00m, 1.00m);

    public decimal ProcessingFee(decimal gross) =>
        Math.Round(gross * Percent, 2, MidpointRounding.AwayFromZero) + FixedFee;
}

public sealed class Payment
{
    internal Payment(string id, string merchantId, decimal gross, decimal fee) =>
        (Id, MerchantId, Gross, Fee) = (id, merchantId, gross, fee);

    public string Id { get; }
    public string MerchantId { get; }
    public decimal Gross { get; }
    public decimal Fee { get; }
    public decimal Net => Gross - Fee;
    public bool Settled { get; internal set; }

    /// <summary>Amount under open or lost chargebacks; cannot exceed <see cref="Gross"/>.</summary>
    public decimal Disputed { get; internal set; }
}

public enum PayoutStatus { InTransit, Paid, Failed }

public sealed class Payout
{
    internal Payout(string id, string merchantId, decimal amount) =>
        (Id, MerchantId, Amount) = (id, merchantId, amount);

    public string Id { get; }
    public string MerchantId { get; }
    public decimal Amount { get; }
    public PayoutStatus Status { get; internal set; } = PayoutStatus.InTransit;
}

public enum ChargebackStatus { Open, Won, Lost }

public sealed class Chargeback
{
    internal Chargeback(string id, Payment payment, decimal amount, decimal fee) =>
        (Id, Payment, Amount, Fee) = (id, payment, amount, fee);

    public string Id { get; }
    public Payment Payment { get; }
    public decimal Amount { get; }
    public decimal Fee { get; }
    public ChargebackStatus Status { get; internal set; } = ChargebackStatus.Open;
}

/// <summary>
/// Payments, payouts and chargebacks for a marketplace, in one currency, recorded in a
/// <see cref="Ledger"/>. Every method is safe to call again with the same id (webhooks get retried).
///
/// Money flow, per merchant:
///   capture    Dr cash (gross)                 Cr pending (net), fee revenue (fee)
///   settle     Dr pending (net)                Cr available (net)
///   payout     Dr available (amount)           Cr payouts in transit
///     paid     Dr payouts in transit           Cr cash
///     failed   Dr payouts in transit           Cr available       (money goes back)
///   chargeback Dr available (amount + fee)     Cr cash (amount), fee revenue (fee)
///     won      Dr cash (amount)                Cr available       (the fee is kept)
///     lost     nothing more to post: the merchant already bore it
/// </summary>
public sealed class PaymentsBook(Ledger ledger, FeeSchedule fees)
{
    // The only lock: this class is the ledger's only writer, and it also keeps read-then-post
    // steps atomic, so two payouts cannot both see the same balance.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Payment> _payments = [];
    private readonly Dictionary<string, Payout> _payouts = [];
    private readonly Dictionary<string, Chargeback> _chargebacks = [];

    public Payment RecordCapture(string paymentId, string merchantId, decimal gross)
    {
        if (gross <= 0)
            throw new ArgumentOutOfRangeException(nameof(gross), "A captured amount must be positive.");

        var fee = fees.ProcessingFee(gross);
        if (fee >= gross)
            throw new ArgumentOutOfRangeException(nameof(gross), $"The fee {fee} would eat the whole payment.");

        lock (_gate)
        {
            var payment = new Payment(paymentId, merchantId, gross, fee);
            // Same id with other data makes the ledger throw, before anything changes here.
            ledger.Post($"capture:{paymentId}", $"Capture {paymentId} for {merchantId}",
                Posting.Debit(Accounts.Cash, gross),
                Posting.Credit(Accounts.MerchantPending(merchantId), payment.Net),
                Posting.Credit(Accounts.FeeRevenue, fee));

            return _payments.TryAdd(paymentId, payment) ? payment : _payments[paymentId];
        }
    }

    public void Settle(string paymentId)
    {
        lock (_gate)
        {
            var payment = GetPayment(paymentId);
            if (payment.Settled)
                return;

            ledger.Post($"settle:{paymentId}", $"Settle {paymentId}",
                Posting.Debit(Accounts.MerchantPending(payment.MerchantId), payment.Net),
                Posting.Credit(Accounts.MerchantAvailable(payment.MerchantId), payment.Net));
            payment.Settled = true;
        }
    }

    /// <summary>What the platform owes the merchant now; negative when the merchant owes the platform.</summary>
    public decimal AvailableBalance(string merchantId)
    {
        lock (_gate)
            return -ledger.Balance(Accounts.MerchantAvailable(merchantId));
    }

    public decimal PendingBalance(string merchantId)
    {
        lock (_gate)
            return -ledger.Balance(Accounts.MerchantPending(merchantId));
    }

    public IReadOnlyList<JournalEntry> Entries()
    {
        lock (_gate)
            return ledger.Entries.ToArray();
    }

    public IReadOnlyList<(Account Account, decimal Balance)> Balances()
    {
        lock (_gate)
            return ledger.Balances();
    }

    public bool IsInBalance()
    {
        lock (_gate)
            return ledger.IsInBalance();
    }

    /// <summary>
    /// Pays out the whole available balance. Returns null when it is below the minimum,
    /// including when chargebacks made it negative: that debt is carried forward and
    /// later sales pay it back before the merchant is paid again.
    /// </summary>
    public Payout? CreatePayout(string payoutId, string merchantId)
    {
        lock (_gate)
        {
            if (_payouts.TryGetValue(payoutId, out var existing))
                return existing;

            var available = AvailableBalance(merchantId);
            if (available < fees.MinimumPayout)
                return null;

            ledger.Post($"payout:{payoutId}", $"Payout {payoutId} to {merchantId}",
                Posting.Debit(Accounts.MerchantAvailable(merchantId), available),
                Posting.Credit(Accounts.PayoutsInTransit, available));

            var payout = new Payout(payoutId, merchantId, available);
            _payouts.Add(payoutId, payout);
            return payout;
        }
    }

    /// <summary>The bank confirmed the transfer.</summary>
    public void ConfirmPayout(string payoutId)
    {
        lock (_gate)
        {
            var payout = GetPayout(payoutId);
            if (!Transition(payout.Status, PayoutStatus.InTransit, PayoutStatus.Paid, payoutId))
                return;

            ledger.Post($"payout-paid:{payoutId}", $"Payout {payoutId} paid",
                Posting.Debit(Accounts.PayoutsInTransit, payout.Amount),
                Posting.Credit(Accounts.Cash, payout.Amount));
            payout.Status = PayoutStatus.Paid;
        }
    }

    /// <summary>The bank returned the transfer (closed account, wrong IBAN...): the money goes back.</summary>
    public void FailPayout(string payoutId)
    {
        lock (_gate)
        {
            var payout = GetPayout(payoutId);
            if (!Transition(payout.Status, PayoutStatus.InTransit, PayoutStatus.Failed, payoutId))
                return;

            ledger.Post($"payout-failed:{payoutId}", $"Payout {payoutId} failed, funds returned",
                Posting.Debit(Accounts.PayoutsInTransit, payout.Amount),
                Posting.Credit(Accounts.MerchantAvailable(payout.MerchantId), payout.Amount));
            payout.Status = PayoutStatus.Failed;
        }
    }

    /// <summary>
    /// The card network pulled the money back. It is taken from the merchant's available
    /// balance at once, with the chargeback fee, even if that makes the balance negative.
    /// </summary>
    public Chargeback OpenChargeback(string chargebackId, string paymentId, decimal amount)
    {
        lock (_gate)
        {
            if (_chargebacks.TryGetValue(chargebackId, out var existing))
                return existing;

            var payment = GetPayment(paymentId);
            if (amount <= 0)
                throw new ArgumentOutOfRangeException(nameof(amount), "A chargeback amount must be positive.");
            if (payment.Disputed + amount > payment.Gross)
                throw new InvalidOperationException(
                    $"Chargebacks on {paymentId} would exceed its amount {payment.Gross}.");

            var fee = fees.ChargebackFee;
            ledger.Post($"chargeback:{chargebackId}", $"Chargeback {chargebackId} on {paymentId}",
                Posting.Debit(Accounts.MerchantAvailable(payment.MerchantId), amount + fee),
                Posting.Credit(Accounts.Cash, amount),
                Posting.Credit(Accounts.FeeRevenue, fee));

            var chargeback = new Chargeback(chargebackId, payment, amount, fee);
            payment.Disputed += amount;
            _chargebacks.Add(chargebackId, chargeback);
            return chargeback;
        }
    }

    /// <summary>The dispute was decided for the merchant: the amount comes back, the fee does not.</summary>
    public void WinChargeback(string chargebackId)
    {
        lock (_gate)
        {
            var chargeback = GetChargeback(chargebackId);
            if (!Transition(chargeback.Status, ChargebackStatus.Open, ChargebackStatus.Won, chargebackId))
                return;

            ledger.Post($"chargeback-won:{chargebackId}", $"Chargeback {chargebackId} won",
                Posting.Debit(Accounts.Cash, chargeback.Amount),
                Posting.Credit(Accounts.MerchantAvailable(chargeback.Payment.MerchantId), chargeback.Amount));
            chargeback.Payment.Disputed -= chargeback.Amount;
            chargeback.Status = ChargebackStatus.Won;
        }
    }

    /// <summary>The dispute was decided for the cardholder. The money was already taken, so nothing is posted.</summary>
    public void LoseChargeback(string chargebackId)
    {
        lock (_gate)
        {
            var chargeback = GetChargeback(chargebackId);
            if (Transition(chargeback.Status, ChargebackStatus.Open, ChargebackStatus.Lost, chargebackId))
                chargeback.Status = ChargebackStatus.Lost;
        }
    }

    public Payment GetPayment(string id)
    {
        lock (_gate)
            return _payments.TryGetValue(id, out var p) ? p : throw new KeyNotFoundException($"Unknown payment {id}.");
    }

    public Payout GetPayout(string id)
    {
        lock (_gate)
            return _payouts.TryGetValue(id, out var p) ? p : throw new KeyNotFoundException($"Unknown payout {id}.");
    }

    public Chargeback GetChargeback(string id)
    {
        lock (_gate)
            return _chargebacks.TryGetValue(id, out var c) ? c : throw new KeyNotFoundException($"Unknown chargeback {id}.");
    }

    /// <summary>
    /// True when <paramref name="current"/> is <paramref name="from"/> and the change should happen;
    /// false when it already happened (a retry); throws for any other change.
    /// </summary>
    private static bool Transition<T>(T current, T from, T to, string id) where T : struct, Enum
    {
        if (EqualityComparer<T>.Default.Equals(current, to))
            return false;
        if (!EqualityComparer<T>.Default.Equals(current, from))
            throw new InvalidOperationException($"{id} is {current} and cannot become {to}.");
        return true;
    }
}
