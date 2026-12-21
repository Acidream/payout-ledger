namespace PayoutLedger.Infrastructure.Persistence;

/// <summary>
/// A Stripe event the ledger refused (a rule broke, e.g. another currency or an unknown merchant).
/// Kept so someone can look at it, and retried by reconciliation until it posts.
/// </summary>
public sealed class StripeEventIssue
{
    private StripeEventIssue() => (EventId, Type, Reason, Payload) = (null!, null!, null!, null!); // for EF Core

    public StripeEventIssue(string eventId, string type, string? account, string reason, string payload, DateTimeOffset receivedAt) =>
        (EventId, Type, Account, Reason, Payload, ReceivedAt) = (eventId, type, account, reason, payload, receivedAt);

    public long Id { get; private set; }
    public string EventId { get; private set; }
    public string Type { get; private set; }

    /// <summary>The connected account the event happened on; null for the platform's own.</summary>
    public string? Account { get; private set; }

    public string Reason { get; private set; }
    public string Payload { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }

    public void Resolve(DateTimeOffset now) => ResolvedAt = now;

    public void StillRefused(string reason) => Reason = reason;
}

/// <summary>How far reconciliation has read one account's Stripe events.</summary>
public sealed class StripeEventCursor
{
    private StripeEventCursor() => Account = null!; // for EF Core

    public StripeEventCursor(string account) => Account = account;

    /// <summary>"platform", or a connected account id.</summary>
    public string Account { get; private set; }

    /// <summary>When the newest event read so far was created; before any was read, where the first replay started.</summary>
    public DateTimeOffset? ReadUpTo { get; set; }
}
