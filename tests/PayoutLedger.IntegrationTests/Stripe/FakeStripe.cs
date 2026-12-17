using PayoutLedger.Application;
using PayoutLedger.Stripe;
using Stripe;

namespace PayoutLedger.IntegrationTests.Stripe;

/// <summary>
/// Stripe in memory: what the integration asked it to do, and what it answers. Tests set its
/// answers (charges, accounts, events, balance) and make calls fail on purpose.
/// </summary>
internal sealed class FakeStripe : IStripeGateway
{
    public Dictionary<string, ChargeFacts> Charges { get; } = [];
    public Dictionary<string, AccountFacts> Accounts { get; } = [];

    /// <summary>Events Stripe has, by account (null: the platform), for reconciliation's replay.</summary>
    public List<(string? Account, Event Event)> Events { get; } = [];

    public BalanceFacts Balance { get; set; } = new(0, 0);

    /// <summary>Transfers by ledger payout id.</summary>
    public Dictionary<string, TransferFacts> Transfers { get; } = [];

    /// <summary>Payouts on connected accounts by ledger payout id.</summary>
    public Dictionary<string, (string Account, ConnectedPayoutFacts Payout)> ConnectedPayouts { get; } = [];

    public int TransferCalls { get; private set; }

    /// <summary>The ledger payout of every transfer and payout Stripe made, a second one for the same payout included.</summary>
    public List<string> TransfersMade { get; } = [];
    public List<string> PayoutsMade { get; } = [];

    /// <summary>Idempotency keys Stripe still remembers: a request with one of them gets what the first one did.</summary>
    private readonly HashSet<string> _idempotencyKeys = [];

    /// <summary>Set to make the next calls of that kind fail.</summary>
    public Exception? FailTransfers { get; set; }
    public Exception? FailConnectedPayouts { get; set; }
    public Exception? FailReversals { get; set; }

    /// <summary>Connected accounts whose events cannot be listed, and the error listing them throws.</summary>
    public Dictionary<string, Exception> FailEventListing { get; } = [];

    /// <summary>Set to make the next calls of that kind do their work, then fail as if the response were lost on the way back.</summary>
    public Exception? LoseTransferResponses { get; set; }
    public Exception? LoseConnectedPayoutResponses { get; set; }

    /// <summary>A day passes: Stripe removes idempotency keys after 24 hours and takes a request that reuses one as new.</summary>
    public void ForgetIdempotencyKeys() => _idempotencyKeys.Clear();

    public Task<ChargeFacts> GetPaymentChargeAsync(string paymentIntentId, CancellationToken cancellationToken) =>
        Charges.TryGetValue(paymentIntentId, out var charge)
            ? Task.FromResult(charge)
            : throw new NotFoundException($"PaymentIntent {paymentIntentId} has no charge yet.");

    public Task<AccountFacts> GetAccountAsync(string accountId, CancellationToken cancellationToken) =>
        Accounts.TryGetValue(accountId, out var account)
            ? Task.FromResult(account)
            : throw new StripeRefusedException($"No such account: '{accountId}'");

    public Task<IReadOnlyList<Event>> ListEventsAsync(string? account, DateTimeOffset createdAfter, CancellationToken cancellationToken) =>
        account is not null && FailEventListing.TryGetValue(account, out var error)
            ? throw error
            : Task.FromResult<IReadOnlyList<Event>>(Events
            .Where(e => e.Account == account && e.Event.Created > createdAfter.UtcDateTime)
            .Select(e => e.Event)
            .OrderBy(e => e.Created)
            .ToList());

    public Task<BalanceFacts> GetPlatformBalanceAsync(string currency, CancellationToken cancellationToken) => Task.FromResult(Balance);

    public Task<TransferFacts?> FindTransferAsync(string payoutId, CancellationToken cancellationToken) =>
        Task.FromResult(Transfers.GetValueOrDefault(payoutId));

    public Task<ConnectedPayoutFacts?> FindConnectedPayoutAsync(string account, string payoutId, DateTimeOffset createdAfter, CancellationToken cancellationToken) =>
        Task.FromResult(ConnectedPayouts.TryGetValue(payoutId, out var payout) && payout.Account == account ? payout.Payout : null);

    public Task SendTransferAsync(string payoutId, string account, long amount, string currency, CancellationToken cancellationToken)
    {
        TransferCalls++;
        if (FailTransfers is { } error)
            throw error;
        if (_idempotencyKeys.Add($"{payoutId}:transfer"))
        {
            TransfersMade.Add(payoutId);
            Transfers.TryAdd(payoutId, new TransferFacts($"tr_{payoutId}", amount, 0));
            Balance = Balance with { Available = Balance.Available - amount };
        }
        if (LoseTransferResponses is { } lost)
            throw lost;
        return Task.CompletedTask;
    }

    public Task CreateConnectedPayoutAsync(string payoutId, string account, long amount, string currency, CancellationToken cancellationToken)
    {
        if (FailConnectedPayouts is { } error)
            throw error;
        if (_idempotencyKeys.Add($"{payoutId}:payout"))
        {
            PayoutsMade.Add(payoutId);
            ConnectedPayouts.TryAdd(payoutId, (account, new ConnectedPayoutFacts($"po_stripe_{payoutId}", "pending")));
        }
        if (LoseConnectedPayoutResponses is { } lost)
            throw lost;
        return Task.CompletedTask;
    }

    public Task ReverseTransferAsync(string payoutId, CancellationToken cancellationToken)
    {
        if (FailReversals is { } error)
            throw error;
        if (Transfers.TryGetValue(payoutId, out var transfer) && transfer.AmountReversed < transfer.Amount)
        {
            Transfers[payoutId] = transfer with { AmountReversed = transfer.Amount };
            Balance = Balance with { Available = Balance.Available + transfer.Amount - transfer.AmountReversed };
        }
        return Task.CompletedTask;
    }

    public Task<string> CreateTestMerchantAsync(string country, string currency, CancellationToken cancellationToken)
    {
        var id = $"acct_test{Accounts.Count + 1}";
        Accounts[id] = new AccountFacts(id, PayoutsEnabled: false);
        return Task.FromResult(id);
    }

    public Task<string> CreateTestPaymentAsync(string account, long amount, string currency, string paymentMethod, CancellationToken cancellationToken) =>
        Task.FromResult($"pi_test_{Guid.NewGuid():N}");
}
