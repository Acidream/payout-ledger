# Payout ledger sample (.NET 10, Clean Architecture, SQL Server)

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![SQL Server](https://img.shields.io/badge/SQL%20Server-LocalDB-CC2927?logo=microsoftsqlserver&logoColor=white)](https://learn.microsoft.com/sql/database-engine/configure-windows/sql-server-express-localdb)
[![Stripe](https://img.shields.io/badge/Stripe-test%20mode%20only-635BFF?logo=stripe&logoColor=white)](https://docs.stripe.com/connect)

A double-entry ledger for a marketplace: payments are captured and settled, merchants get paid out, and chargebacks pull money back. It runs on its own, or connected to Stripe's test mode (see [Stripe](#stripe)).

```
src/PayoutLedger.Domain          Entities and rules. No dependencies.
  Ledger/                        Account, Posting, JournalEntry, AccountBalance, Adjustment
  Payments/                      Payment, Payout, Chargeback, FeeSchedule
  Merchant.cs                    A merchant, known by their payment processor account
src/PayoutLedger.Application     Use cases (PaymentsService), the IPaymentsStore port and the outbox port. Depends on Domain.
src/PayoutLedger.Infrastructure  EF Core + SQL Server: PaymentsDbContext, EfPaymentsStore, the outbox. Depends on Application.
src/PayoutLedger.Stripe          Stripe.net: event handling, outbox runner, reconciliation, jobs. Depends on Infrastructure.
src/PayoutLedger.Web             ASP.NET Core host: Stripe webhooks, endpoints, commands.
samples/PayoutLedger.Demo        Offline composition root: wires the layers, runs one merchant's month.
tests/PayoutLedger.Domain.Tests        Rules, no database.
tests/PayoutLedger.IntegrationTests    Use cases and the Stripe integration (fake Stripe) against a real SQL Server database per test;
                                       plus one run against real Stripe test mode when a key is set.
```

Dependencies point inwards: Stripe and Web → Infrastructure → Application → Domain. The domain entities decide what may happen and which postings that produces; the application loads them, calls them, and posts the result in one transaction; only Infrastructure knows about EF Core and SQL Server, and only the Stripe project knows about Stripe.

Run it (needs [SQL Server Express LocalDB](https://learn.microsoft.com/sql/database-engine/configure-windows/sql-server-express-localdb), which comes with Visual Studio):

```
dotnet run --project samples/PayoutLedger.Demo
dotnet test
```

The demo drops and recreates the `PayoutLedger` database on `(localdb)\MSSQLLocalDB` each run; each integration test creates its own database and drops it afterwards. To use another SQL Server, set `PAYOUT_LEDGER_DEMO_DB` (demo; its database is dropped, so never the web host's) or `PAYOUT_LEDGER_TEST_DB` (tests) to a connection string.

## Rules

- Every payment, payout and chargeback is for a registered merchant. A merchant is paid out only while their payment processor lets them receive money (`PayoutsEnabled`); until then their available balance waits.
- One currency. Amounts are `decimal`, never `double`, with at most 4 decimal places: an amount with more is refused, not rounded, so every entry that balances also balances once stored. Fees are whole cents: the fixed fees must be, and the percentage part is rounded to cents.
- Postings are signed: debits positive, credits negative. Every journal entry sums to zero and is never changed. A balance is debits minus credits: cash is positive, what the platform owes merchants is negative.
- Every entry records its operation (capture, settle, payout...) and the payment, payout, chargeback or adjustment it was for. A unique index allows one entry per operation and row, so retried webhooks post once.
- Every use case is safe to call again with the same id, and refused if called again with the same id but other data (another amount, payment or merchant).
- Every use case runs in one transaction, and two concurrency rules keep parallel use cases correct (written into `IPaymentsStore`):
  - **Balances are locked.** `LockBalanceAsync` reads the row `WITH (UPDLOCK, HOLDLOCK)` and holds it until commit, so two payouts cannot both read the same balance. A unit locks balances in ordinal order of their account codes, so use cases never deadlock on each other's balances. `ReadBalanceAsync` takes no lock and is only for showing a balance.
  - **Payments, payouts and chargebacks are versioned.** They are read without a lock but carry a `rowversion` column, so if confirm and fail of one payout (or two chargebacks on one payment, or win and lose of one chargeback) run at once, the second to save gets a concurrency conflict.
- A unit that loses a race (a version conflict, a deadlock, or the same webhook inserting the same payment twice at once) is rolled back and run again from the start. On the second run it sees the winner's change: the one-entry-per-operation checks make it a no-op, or a domain rule refuses it. `ConcurrencyTests` forces each of these races.
- A payout takes the whole available balance, and only if it is at least the minimum, which must be positive.
- A chargeback is taken from the merchant's available balance at once, with a 15.00 fee, even if that makes it negative. The merchant then owes the platform, later sales pay that back, and no payout happens until the balance is positive again.
- A won chargeback returns the amount but keeps the fee. A lost one posts nothing more.
- What no use case covers is posted by hand as an **adjustment**: an amount from one account to another, with a reason and an id of its own, so entering it twice posts it once. It is never changed; a wrong one is put right by another, the other way round.
- Two kinds of fee: **fee** is what the platform charges the merchant (`FeeSchedule`), **processor fee** is what the payment processor (Stripe) charges the platform. Processor fees are an expense, and cash is posted net of them, so the ledger's cash matches the processor's balance. Offline they are zero and their postings are left out.
- A payout's money is sent by the processor only after its unit commits: the use case leaves an instruction in the outbox, saved with its entry (see [Stripe](#stripe)).

| Event | Debit | Credit |
|---|---|---|
| Capture | cash (gross − processor fee), processor fees | merchant pending (net), fee revenue (fee) |
| Settle | merchant pending | merchant available |
| Payout created | merchant available | payouts in transit |
| Payout paid | payouts in transit | cash |
| Payout failed | payouts in transit | merchant available |
| Payout returned (failed after it was paid) | cash | merchant available |
| Chargeback opened | merchant available (amount + fee), processor fees (processor's dispute fee) | cash (amount + processor's dispute fee), fee revenue (fee) |
| Chargeback won | cash (amount + processor fee returned) | merchant available (amount), processor fees (returned) |
| Adjustment | the account a person names | the other account they name |

## Stripe

The design, and why, is in [`docs/stripe-integration.md`](docs/stripe-integration.md). In short: Stripe Connect with Custom accounts and separate charges and transfers, so the money waits on the platform's Stripe balance until the ledger pays a merchant out. Test mode only: the host refuses a live key.

| Stripe | Ledger |
|---|---|
| `payment_intent.succeeded` (merchant in `metadata[merchant]`) | capture, with Stripe's fee and the date the money becomes available |
| *(settle job, every 15 min)* | settle payments whose money is available |
| *(payout job, daily)* | pay out every merchant with payouts enabled; the outbox sends a Transfer, then a Payout on their account |
| `charge.dispute.funds_withdrawn` / `funds_reinstated` / `closed` (lost) | chargeback opened / won / lost, with Stripe's dispute fee |
| `payout.paid` / `payout.failed` (connected account) | payout confirmed / transfer reversed, then payout failed, or returned if it was paid: a bank can send a payout back days after Stripe called it paid, and events come in any order |
| `account.updated` (connected account) | `PayoutsEnabled`, read again from Stripe |
| `charge.refunded` | refused and kept as an issue: refunds are not in this sample |

Webhooks answer 400 for a missing or bad signature, 500 when the event refers to something not known yet (Stripe retries), and 200 otherwise; an event the ledger refuses, or whose request to Stripe Stripe refuses, is kept in `StripeEventIssues`. Reconciliation (hourly, or `reconcile`) replays events the webhooks missed, settles stuck payouts by what Stripe did, retries refused events, and reports any balance that is not the sum of its postings and any cash difference it cannot explain. A returned payout whose transfer Stripe refuses to take back, and a refused payout still in transit, are reported and tried again each run. A wrong or expired API key is not a refusal: what it held up is tried again. Reconciliation never posts a guess: a person who knows the cause posts it with `adjust`. An event that still waits for something an hour after it happened is kept as an issue, so replay goes on past it; a step that fails is reported and the run goes on with the next.

`/merchants`, `/merchants/{id}/payouts` and `/reconcile` answer requests from this machine only, as the sample has no sign-in; the webhooks are open, checked by Stripe's signature.

Run it against your Stripe test account (a platform with Connect enabled). Set that account's own payout schedule to manual in its payout settings: automatic payouts would send the money merchants are waiting for to the platform's bank, and leave too little for their transfers. Use the [Stripe CLI](https://docs.stripe.com/stripe-cli) to forward events:

```
cd src/PayoutLedger.Web
dotnet user-secrets set Stripe:SecretKey sk_test_...
stripe listen --forward-to localhost:5000/stripe/webhooks --forward-connect-to localhost:5000/stripe/connect-webhooks
dotnet user-secrets set Stripe:WebhookSecret whsec_...          # printed by stripe listen
dotnet user-secrets set Stripe:ConnectWebhookSecret whsec_...   # the same secret when using stripe listen
dotnet run                                  # http://localhost:5000, Development: reads user-secrets

# in another terminal, from src/PayoutLedger.Web
dotnet run -- onboard                       # a Custom account with Stripe's test data
dotnet run -- pay acct_... 100.00           # a test card payment; pm_card_createDispute as a 4th argument for a dispute
dotnet run -- merchants                     # balances
dotnet run -- payout acct_...               # or wait for the daily run
dotnet run -- reconcile

# corrections by hand: adjust <id> <debit account> <credit account> <amount> <reason>
dotnet run -- adjust fee-2026-12 platform:processor_fees platform:cash 2.00 "Stripe's monthly fee"
dotnet run -- adjust draw-1 platform:bank platform:cash 50.00 "Fees earned, paid out to our bank"
dotnet run -- adjust refund-1 acct_...:available platform:cash 10.00 "Refund made in Stripe's dashboard"
```

`Stripe:Currency` (default `eur`, two-decimal currencies only) and `Stripe:MerchantCountry` (default `DE`) are in `appsettings.json`; they must suit your platform account. The host uses the `PayoutLedgerStripe` database on LocalDB, or `ConnectionStrings:PayoutLedger` / `PAYOUT_LEDGER_DB`; it is created on start and, without migrations, must be dropped by hand when the schema changes.

`dotnet test` runs the integration against a fake Stripe. To also run the whole flow against Stripe test mode (onboard, pay, settle, pay out, dispute), set `STRIPE_TEST_SECRET_KEY`; `STRIPE_TEST_CURRENCY` and `STRIPE_TEST_COUNTRY` default to `eur` and `DE`.

## Tables

A larger drawing of the same schema, with notes on what it does not show, is in [`er-diagram.html`](er-diagram.html): open it in a browser.

Money columns are `decimal(19,4)`. `Merchants`, `Payments`, `Payouts`, `Chargebacks`, `Adjustments` (corrections by hand), `OperationTypes` (names of the journal's operations), `JournalEntries`, `Postings` (one row per line of an entry) and `AccountBalances` (running balance per account, updated in the same transaction as the entry). The Stripe integration adds `Outbox` (what Stripe must do for a payout, saved with its entry), `StripeEventIssues` (events the ledger refused, or that waited too long for what they refer to) and `StripeEventCursors` (how far reconciliation has replayed each account's events); they have no foreign keys and are left out of the diagram below.

Rows are joined by the database's own `bigint` ids. The id a merchant, payment, payout, chargeback or adjustment has outside (the processor's, which callers and retries send) is kept apart in a unique `ExternalId`, at most 64 characters, upper and lower case being different as they are at Stripe; the use cases take and find rows by it. The numeric ids come from HiLo sequences, so EF Core assigns one on `Add` and the journal entry saved with the row can name it; `JournalEntries.Sequence` stays an identity column, as it records posting order.

Solid lines are foreign keys: `Chargebacks` and `Postings` cascade on delete, the journal's and the merchants' never do. Each journal entry names its operation and the payment, payout, chargeback or adjustment it posted for (a chargeback entry names its payment too). The unique index `UX_JournalEntries_Source` on (`OperationTypeId`, `PaymentId`, `PayoutId`, `ChargebackId`, `AdjustmentId`) allows one entry per operation and row, counting NULLs as equal, and the check constraint `CK_JournalEntries_Source` makes each operation set exactly its own ids. The dotted line is kept by convention only: a posting's `Account` is the key of its balance row. Payments, payouts and chargebacks name their merchant by `Merchants.Id`, and a merchant's money is in the accounts `merchant:{Id}:pending` and `merchant:{Id}:available`, named by that numeric id; their Stripe account (`acct_…`) is their `ExternalId`.

```mermaid
erDiagram
    Merchants ||--o{ Payments : "sold by"
    Merchants ||--o{ Chargebacks : "charged to"
    Merchants ||--o{ Payouts : "paid to"
    Payments ||--o{ Chargebacks : "disputed by"
    JournalEntries ||--|{ Postings : "2+ lines"
    Postings }o..|| AccountBalances : "sum into"
    OperationTypes ||--o{ JournalEntries : "names"
    Payments |o--o{ JournalEntries : "capture, settle, chargeback"
    Payouts |o--o{ JournalEntries : "payout, paid, failed, returned"
    Chargebacks |o--o{ JournalEntries : "opened, won"
    Adjustments |o--o{ JournalEntries : "posted by hand"

    Merchants {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "Stripe acct_, max 64"
        bit PayoutsEnabled
        rowversion Version
    }
    Payments {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "Stripe pi_, max 64"
        bigint MerchantId FK
        decimal Gross
        decimal Fee "ours"
        decimal ProcessorFee "Stripe's"
        datetimeoffset SettlesOn "nullable"
        bit Settled
        decimal Disputed
        rowversion Version
    }
    Chargebacks {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "max 64"
        bigint PaymentId FK
        bigint MerchantId FK
        decimal Amount
        decimal Fee "ours"
        decimal ProcessorFee "Stripe's"
        decimal ProcessorFeeReturned
        nvarchar Status "Open, Won, Lost"
        rowversion Version
    }
    Payouts {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "max 64"
        bigint MerchantId FK
        decimal Amount
        datetimeoffset CreatedAt
        nvarchar Status "InTransit, Paid, Failed"
        rowversion Version
    }
    Adjustments {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "chosen by hand, max 64"
        nvarchar Debit "account"
        nvarchar Credit "account"
        decimal Amount
        nvarchar Reason
        datetimeoffset CreatedAt
    }
    OperationTypes {
        int Id PK
        nvarchar Name UK
    }
    JournalEntries {
        bigint Sequence PK "identity"
        int OperationTypeId FK "unique with the four ids"
        bigint PaymentId FK "nullable"
        bigint PayoutId FK "nullable"
        bigint ChargebackId FK "nullable"
        bigint AdjustmentId FK "nullable"
        nvarchar Description
        datetimeoffset PostedAt
    }
    Postings {
        bigint JournalEntrySequence PK, FK
        int Line PK
        nvarchar Account "indexed"
        decimal Amount "debit +, credit -"
    }
    AccountBalances {
        nvarchar Account PK
        decimal Balance
    }
```

## Not in this sample

EF Core migrations (the schema is created with `EnsureCreated`), Stripe live mode, onboarding forms for real merchants, multiple currencies, reserves or rolling holds, refunds, partial payouts, and running the jobs on more than one instance.
