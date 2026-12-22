using System.Net;
using PayoutLedger.Application;
using Stripe;

namespace PayoutLedger.Stripe;

/// <summary><see cref="IStripeGateway"/> with Stripe.net.</summary>
internal sealed class StripeGateway(StripeClient client) : IStripeGateway
{
    /// <summary>Metadata key that names the ledger payout on Stripe's transfers and payouts.</summary>
    internal const string LedgerPayoutKey = "ledger_payout";

    public Task<ChargeFacts> GetPaymentChargeAsync(string paymentIntentId, CancellationToken cancellationToken) => Call(async () =>
    {
        var intent = await client.V1.PaymentIntents.GetAsync(paymentIntentId,
            new PaymentIntentGetOptions { Expand = ["latest_charge.balance_transaction"] }, cancellationToken: cancellationToken);
        var charge = intent.LatestCharge
            ?? throw new NotFoundException($"PaymentIntent {paymentIntentId} has no charge yet.");
        var transaction = charge.BalanceTransaction
            ?? throw new NotFoundException($"Charge {charge.Id} has no balance transaction yet.");
        // What was captured, not what was authorized: a partial capture takes less than the charge's amount.
        return new ChargeFacts(charge.AmountCaptured, charge.Currency, transaction.Fee, transaction.Currency, Utc(transaction.AvailableOn));
    });

    public Task<AccountFacts> GetAccountAsync(string accountId, CancellationToken cancellationToken) => Call(async () =>
    {
        var account = await client.V1.Accounts.GetAsync(accountId, cancellationToken: cancellationToken);
        return new AccountFacts(account.Id, account.PayoutsEnabled && account.Capabilities?.Transfers == "active");
    });

    public Task<IReadOnlyList<Event>> ListEventsAsync(string? account, DateTimeOffset createdAfter, CancellationToken cancellationToken) =>
        Call<IReadOnlyList<Event>>(async () =>
        {
            var events = new List<Event>();
            var options = new EventListOptions { Created = new DateRangeOptions { GreaterThan = createdAfter.UtcDateTime }, Limit = 100 };
            await foreach (var stripeEvent in client.V1.Events.ListAutoPagingAsync(options, new RequestOptions { StripeAccount = account }, cancellationToken))
                events.Add(stripeEvent);
            // Stripe lists newest first; replay must run them in the order they happened.
            return events.OrderBy(e => e.Created).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        });

    public Task<BalanceFacts> GetPlatformBalanceAsync(string currency, CancellationToken cancellationToken) => Call(async () =>
    {
        var balance = await client.V1.Balance.GetAsync(cancellationToken: cancellationToken);
        return new BalanceFacts(
            balance.Available.Where(b => b.Currency == currency).Sum(b => b.Amount),
            balance.Pending.Where(b => b.Currency == currency).Sum(b => b.Amount));
    });

    public Task<TransferFacts?> FindTransferAsync(string payoutId, CancellationToken cancellationToken) => Call(async () =>
    {
        var transfers = await client.V1.Transfers.ListAsync(
            new TransferListOptions { TransferGroup = payoutId, Limit = 1 }, cancellationToken: cancellationToken);
        return transfers.Data.FirstOrDefault() is { } transfer
            ? new TransferFacts(transfer.Id, transfer.DestinationId, transfer.Amount, transfer.AmountReversed)
            : null;
    });

    public Task<ConnectedPayoutFacts?> FindConnectedPayoutAsync(string account, string payoutId, DateTimeOffset createdAfter, CancellationToken cancellationToken) => Call(async () =>
    {
        // Stripe cannot filter payouts by metadata: look at each made since the ledger's payout, which are
        // few as the platform makes them all. From an hour earlier, in case Stripe's clock and the host's differ.
        var options = new PayoutListOptions
        {
            Limit = 100,
            Created = new DateRangeOptions { GreaterThanOrEqual = (createdAfter - TimeSpan.FromHours(1)).UtcDateTime },
        };
        var requestOptions = new RequestOptions { StripeAccount = account };
        await foreach (var payout in client.V1.Payouts.ListAutoPagingAsync(options, requestOptions, cancellationToken))
        {
            if (payout.Metadata?.GetValueOrDefault(LedgerPayoutKey) == payoutId)
                return new ConnectedPayoutFacts(payout.Id, payout.Status);
        }
        return null;
    });

    public Task SendTransferAsync(string payoutId, string account, long amount, string currency, CancellationToken cancellationToken) => Call(() =>
        client.V1.Transfers.CreateAsync(
            new TransferCreateOptions
            {
                Amount = amount,
                Currency = currency,
                Destination = account,
                TransferGroup = payoutId,
                Metadata = new() { [LedgerPayoutKey] = payoutId },
            },
            new RequestOptions { IdempotencyKey = $"{payoutId}:transfer" }, cancellationToken));

    public Task CreateConnectedPayoutAsync(string payoutId, string account, long amount, string currency, string requestKey, CancellationToken cancellationToken) => Call(() =>
        client.V1.Payouts.CreateAsync(
            new PayoutCreateOptions { Amount = amount, Currency = currency, Metadata = new() { [LedgerPayoutKey] = payoutId } },
            new RequestOptions { StripeAccount = account, IdempotencyKey = $"{requestKey}:payout" }, cancellationToken));

    public Task ReverseTransferAsync(string payoutId, string requestKey, CancellationToken cancellationToken) => Call(async () =>
    {
        if (await FindTransferAsync(payoutId, cancellationToken) is not { IsReversed: false } transfer)
            return 0;
        await client.V1.Transfers.Reversals.CreateAsync(transfer.Id,
            new TransferReversalCreateOptions { Amount = transfer.Amount - transfer.AmountReversed },
            new RequestOptions { IdempotencyKey = $"{requestKey}:reversal" }, cancellationToken);
        return 0;
    });

    public Task<string> CreateTestMerchantAsync(string country, string currency, CancellationToken cancellationToken) => Call(async () =>
    {
        // Stripe's test-mode values: date of birth 1901-01-01 and line1 "address_full_match" verify at once.
        var account = await client.V1.Accounts.CreateAsync(new AccountCreateOptions
        {
            Type = "custom",
            Country = country,
            Email = $"merchant-{Guid.NewGuid():N}@example.com",
            BusinessType = "individual",
            Capabilities = new AccountCapabilitiesOptions { Transfers = new AccountCapabilitiesTransfersOptions { Requested = true } },
            BusinessProfile = new AccountBusinessProfileOptions { Mcc = "5734", Url = "https://accessible.stripe.com" },
            Individual = new AccountIndividualOptions
            {
                FirstName = "Jenny",
                LastName = "Rosen",
                Email = "jenny.rosen@example.com",
                Phone = "0000000000",
                Dob = new DobOptions { Day = 1, Month = 1, Year = 1901 },
                Address = new AddressOptions { Line1 = "address_full_match", City = TestCity(country), PostalCode = TestPostalCode(country), Country = country },
                IdNumber = country == "US" ? "000000000" : null,
            },
            ExternalAccount = TestBankAccount(country, currency),
            TosAcceptance = new AccountTosAcceptanceOptions { Date = DateTime.UtcNow, Ip = "127.0.0.1" },
            Settings = new AccountSettingsOptions
            {
                // The platform starts every payout itself (see PayoutInstructionRunner).
                Payouts = new AccountSettingsPayoutsOptions { Schedule = new AccountSettingsPayoutsScheduleOptions { Interval = "manual" } },
            },
        }, cancellationToken: cancellationToken);
        return account.Id;
    });

    public Task<string> CreateTestPaymentAsync(string account, long amount, string currency, string paymentMethod, CancellationToken cancellationToken) => Call(async () =>
    {
        var intent = await client.V1.PaymentIntents.CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = amount,
            Currency = currency,
            PaymentMethod = paymentMethod,
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true, AllowRedirects = "never" },
            Metadata = new() { [StripeEventHandler.MerchantKey] = account },
        }, cancellationToken: cancellationToken);
        await client.V1.PaymentIntents.UpdateAsync(intent.Id, new PaymentIntentUpdateOptions { TransferGroup = intent.Id }, cancellationToken: cancellationToken);
        await client.V1.PaymentIntents.ConfirmAsync(intent.Id, new PaymentIntentConfirmOptions(), cancellationToken: cancellationToken);
        return intent.Id;
    });

    private static AccountBankAccountOptions TestBankAccount(string country, string currency) => country switch
    {
        "US" => new() { Country = country, Currency = currency, RoutingNumber = "110000000", AccountNumber = "000123456789" },
        "GB" => new() { Country = country, Currency = currency, RoutingNumber = "108800", AccountNumber = "00012345" },
        _ when TestIbans.TryGetValue(country, out var iban) => new() { Country = country, Currency = currency, AccountNumber = iban },
        _ => throw new InvalidOperationException($"No Stripe test bank account is set up here for {country}; use one of US, GB, {string.Join(", ", TestIbans.Keys)}."),
    };

    // Stripe's test IBANs that pay out successfully.
    private static readonly Dictionary<string, string> TestIbans = new()
    {
        ["DE"] = "DE89370400440532013000",
        ["FR"] = "FR1420041010050500013M02606",
        ["NL"] = "NL39RABO0300065264",
        ["AT"] = "AT611904300234573201",
        ["ES"] = "ES0700120345030000067890",
        ["IT"] = "IT40S0542811101000000123456",
    };

    private static string TestCity(string country) => country switch { "US" => "San Francisco", "GB" => "London", _ => "Berlin" };

    private static string TestPostalCode(string country) => country switch { "US" => "94111", "GB" => "EC1A 1BB", _ => "10115" };

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    private static Task Call(Func<Task> call) => Call(async () => { await call(); return 0; });

    /// <summary>Turns Stripe's final refusals into <see cref="StripeRefusedException"/>; everything else may be retried.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (StripeException ex) when (IsFinal(ex))
        {
            throw new StripeRefusedException(ex.StripeError?.Message ?? ex.Message, ex);
        }
    }

    private static bool IsFinal(StripeException ex) => ex.HttpStatusCode switch
    {
        // An idempotent request still running, the rate limit, a failure outside Stripe: they pass with time.
        HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests or HttpStatusCode.FailedDependency => false,
        // The key is wrong or expired, or lacks a permission. That says nothing about what was asked, and
        // is put right in the settings. Except that the platform may no longer act for this account.
        HttpStatusCode.Unauthorized => false,
        HttpStatusCode.Forbidden => ex.StripeError?.Code == "account_invalid",
        var status => (int)status is >= 400 and < 500, // 5xx may pass too
    };
}
