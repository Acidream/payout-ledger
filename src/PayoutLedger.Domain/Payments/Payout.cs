using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PayoutLedger.Domain.Ledger;

namespace PayoutLedger.Domain.Payments;

public enum PayoutStatus { InTransit, Paid, Failed }

public sealed class Payout : ExternallyIdentified
{
    private Payout() { } // for loading from the store

    private Payout(ExternalId externalId, long merchantId, decimal amount, DateTimeOffset createdAt) : base(externalId) =>
        (MerchantId, Amount, CreatedAt) = (merchantId, amount, createdAt);

    /// <summary>The <see cref="ExternallyIdentified.Id"/> of the merchant paid.</summary>
    public long MerchantId { get; private set; }

    public decimal Amount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public PayoutStatus Status { get; private set; } = PayoutStatus.InTransit;

    /// <summary>
    /// Pays out the whole available balance. Returns null when the processor does not let the
    /// merchant receive money now, or when the balance is below the minimum, including when
    /// chargebacks made it zero or negative: that debt is carried forward and later sales pay it
    /// back before the merchant is paid again.
    /// </summary>
    /// <param name="available">The merchant's available balance, locked so no other unit pays it out too.</param>
    public static Payout? Create(
        ExternalId externalId, Merchant merchant, AccountBalance available, FeeSchedule fees, DateTimeOffset now)
    {
        if (available.Account != Accounts.MerchantAvailable(merchant.Id))
            throw new DomainException($"A payout to {merchant.ExternalId} is paid from their available balance, not {available.Account}.");
        if (!merchant.PayoutsEnabled)
            return null;
        var owed = Accounts.OwedToMerchant(available.Balance);
        return owed < fees.MinimumPayout ? null : new Payout(externalId, merchant.Id, owed, now);
    }

    /// <summary>
    /// The id of a merchant's payout of the daily run: who they are outside, and the day. Never their
    /// <see cref="ExternallyIdentified.Id"/>: a new database counts those from 1 again, while the
    /// processor still knows the payouts of the old one by their ids. An outside id too long to fit
    /// goes in as a hash.
    /// </summary>
    public static ExternalId DailyId(Merchant merchant, DateOnly day)
    {
        string For(string who) => string.Create(CultureInfo.InvariantCulture, $"po_{who}_{day:yyyyMMdd}");

        var who = merchant.ExternalId.Value;
        return new ExternalId(For(who).Length <= ExternalId.MaxLength
            ? For(who)
            : For(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(who)))[..32]));
    }

    public bool IsFor(Merchant merchant) => MerchantId == merchant.Id;

    /// <summary>Dr merchant available, Cr payouts in transit.</summary>
    public EntryToPost CreatedEntry() => new(EntrySource.Payout(Id), $"Payout {ExternalId}",
    [
        Posting.Debit(Accounts.MerchantAvailable(MerchantId), Amount),
        Posting.Credit(Accounts.PayoutsInTransit, Amount),
    ]);

    /// <summary>
    /// The bank confirmed the transfer: Dr payouts in transit, Cr cash.
    /// Returns null if already paid (a retry).
    /// </summary>
    public EntryToPost? MarkPaid() => MoveTo(PayoutStatus.Paid) ? new(EntrySource.PayoutPaid(Id), $"Payout {ExternalId} paid",
    [
        Posting.Debit(Accounts.PayoutsInTransit, Amount),
        Posting.Credit(Accounts.Cash, Amount),
    ]) : null;

    /// <summary>
    /// The money did not reach the merchant and is back with the platform. Returns null if already
    /// failed (a retry). In transit: Dr payouts in transit, Cr merchant available. Already paid (the
    /// bank sent it back after confirming it, which processors report days later): the paid entry
    /// stands and a return is posted, Dr cash, Cr merchant available.
    /// </summary>
    public EntryToPost? MarkFailed()
    {
        if (Status == PayoutStatus.Paid)
        {
            Status = PayoutStatus.Failed;
            return new(EntrySource.PayoutReturned(Id), $"Payout {ExternalId} returned after it was paid",
            [
                Posting.Debit(Accounts.Cash, Amount),
                Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
            ]);
        }
        return MoveTo(PayoutStatus.Failed) ? new(EntrySource.PayoutFailed(Id), $"Payout {ExternalId} failed, funds returned",
        [
            Posting.Debit(Accounts.PayoutsInTransit, Amount),
            Posting.Credit(Accounts.MerchantAvailable(MerchantId), Amount),
        ]) : null;
    }

    private bool MoveTo(PayoutStatus target)
    {
        if (!StatusChange.IsDue(Status, PayoutStatus.InTransit, target, $"Payout {ExternalId}"))
            return false;
        Status = target;
        return true;
    }
}
