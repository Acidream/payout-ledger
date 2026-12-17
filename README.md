# Payout ledger sample (.NET 10, Clean Architecture, SQL Server)

A double-entry ledger for a marketplace: payments are captured and settled, merchants get paid out, and chargebacks pull money back.

```
src/PayoutLedger.Domain          Entities and rules. No dependencies.
  Ledger/                        Account, Posting, JournalEntry, AccountBalance
  Payments/                      Payment, Payout, Chargeback, FeeSchedule
src/PayoutLedger.Application     Use cases (PaymentsService) and the IPaymentsStore port. Depends on Domain.
src/PayoutLedger.Infrastructure  EF Core + SQL Server: PaymentsDbContext, EfPaymentsStore. Depends on Application.
samples/PayoutLedger.Demo        Composition root: wires the layers, runs one merchant's month.
tests/PayoutLedger.Domain.Tests        Rules, no database.
tests/PayoutLedger.IntegrationTests    Use cases against a real SQL Server database per test.
```

Dependencies point inwards: Infrastructure → Application → Domain. The domain entities decide what may happen and which postings that produces; the application loads them, calls them, and posts the result in one transaction; only Infrastructure knows about EF Core and SQL Server.

Run it (needs [SQL Server Express LocalDB](https://learn.microsoft.com/sql/database-engine/configure-windows/sql-server-express-localdb), which comes with Visual Studio):

```
dotnet run --project samples/PayoutLedger.Demo
dotnet test
```

The demo drops and recreates the `PayoutLedger` database on `(localdb)\MSSQLLocalDB` each run; each integration test creates its own database and drops it afterwards. To use another SQL Server, set `PAYOUT_LEDGER_DB` (demo) or `PAYOUT_LEDGER_TEST_DB` (tests) to a connection string.

## Rules

- One currency. Amounts are `decimal`, never `double`, with at most 4 decimal places: an amount with more is refused, not rounded, so every entry that balances also balances once stored. Fees are whole cents: the fixed fees must be, and the percentage part is rounded to cents.
- Postings are signed: debits positive, credits negative. Every journal entry sums to zero and is never changed. A balance is debits minus credits: cash is positive, what the platform owes merchants is negative.
- Every entry records its operation (capture, settle, payout...) and the payment, payout or chargeback it was for. A unique index allows one entry per operation and row, so retried webhooks post once.
- Every use case is safe to call again with the same id, and refused if called again with the same id but other data (another amount, payment or merchant).
- Every use case runs in one transaction, and two concurrency rules keep parallel use cases correct (written into `IPaymentsStore`):
  - **Balances are locked.** `LockBalanceAsync` reads the row `WITH (UPDLOCK, HOLDLOCK)` and holds it until commit, so two payouts cannot both read the same balance. A unit locks balances in ordinal order of their account codes, so use cases never deadlock on each other's balances. `ReadBalanceAsync` takes no lock and is only for showing a balance.
  - **Payments, payouts and chargebacks are versioned.** They are read without a lock but carry a `rowversion` column, so if confirm and fail of one payout (or two chargebacks on one payment, or win and lose of one chargeback) run at once, the second to save gets a concurrency conflict.
- A unit that loses a race (a version conflict, a deadlock, or the same webhook inserting the same payment twice at once) is rolled back and run again from the start. On the second run it sees the winner's change: the one-entry-per-operation checks make it a no-op, or a domain rule refuses it. `ConcurrencyTests` forces each of these races.
- A payout takes the whole available balance, and only if it is at least the minimum, which must be positive.
- A chargeback is taken from the merchant's available balance at once, with a 15.00 fee, even if that makes it negative. The merchant then owes the platform, later sales pay that back, and no payout happens until the balance is positive again.
- A won chargeback returns the amount but keeps the fee. A lost one posts nothing more.

| Event | Debit | Credit |
|---|---|---|
| Capture | cash (gross) | merchant pending (net), fee revenue (fee) |
| Settle | merchant pending | merchant available |
| Payout created | merchant available | payouts in transit |
| Payout paid | payouts in transit | cash |
| Payout failed | payouts in transit | merchant available |
| Chargeback opened | merchant available (amount + fee) | cash (amount), fee revenue (fee) |
| Chargeback won | cash | merchant available |

## Tables

A larger drawing of the same schema, with notes on what it does not show, is in [`er-diagram.html`](er-diagram.html): open it in a browser.

Money columns are `decimal(19,4)`. `Payments`, `Payouts`, `Chargebacks`, `OperationTypes` (names of the journal's operations), `JournalEntries`, `Postings` (one row per line of an entry) and `AccountBalances` (running balance per account, updated in the same transaction as the entry).

Rows are joined by the database's own `bigint` ids. The id a payment, payout or chargeback has outside (the processor's, which callers and retries send) is kept apart in a unique `ExternalId`, at most 64 characters; the use cases take and find rows by it. The numeric ids come from HiLo sequences, so EF Core assigns one on `Add` and the journal entry saved with the row can name it; `JournalEntries.Sequence` stays an identity column, as it records posting order.

Solid lines are foreign keys: `Chargebacks` and `Postings` cascade on delete, the journal's never do. Each journal entry names its operation and the payment, payout or chargeback it posted for (a chargeback entry names its payment too). The unique index `UX_JournalEntries_Source` on (`OperationTypeId`, `PaymentId`, `PayoutId`, `ChargebackId`) allows one entry per operation and row, counting NULLs as equal, and the check constraint `CK_JournalEntries_Source` makes each operation set exactly its own ids. The dotted line is kept by convention only: a posting's `Account` is the key of its balance row. There is no merchants table: `MerchantId` is text (at most 64 characters, no `:`), and a merchant's money is in the accounts `merchant:{id}:pending` and `merchant:{id}:available`.

```mermaid
erDiagram
    Payments ||--o{ Chargebacks : "disputed by"
    JournalEntries ||--|{ Postings : "2+ lines"
    Postings }o..|| AccountBalances : "sum into"
    OperationTypes ||--o{ JournalEntries : "names"
    Payments |o--o{ JournalEntries : "capture, settle, chargeback"
    Payouts |o--o{ JournalEntries : "payout, paid, failed"
    Chargebacks |o--o{ JournalEntries : "opened, won"

    Payments {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "max 64"
        nvarchar MerchantId "max 64"
        decimal Gross
        decimal Fee
        bit Settled
        decimal Disputed
        rowversion Version
    }
    Chargebacks {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "max 64"
        bigint PaymentId FK
        nvarchar MerchantId "max 64"
        decimal Amount
        decimal Fee
        nvarchar Status "Open, Won, Lost"
        rowversion Version
    }
    Payouts {
        bigint Id PK "HiLo sequence"
        nvarchar ExternalId UK "max 64"
        nvarchar MerchantId "max 64"
        decimal Amount
        nvarchar Status "InTransit, Paid, Failed"
        rowversion Version
    }
    OperationTypes {
        int Id PK
        nvarchar Name UK
    }
    JournalEntries {
        bigint Sequence PK "identity"
        int OperationTypeId FK "unique with the three ids"
        bigint PaymentId FK "nullable"
        bigint PayoutId FK "nullable"
        bigint ChargebackId FK "nullable"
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

EF Core migrations (the schema is created with `EnsureCreated`), an HTTP API, multiple currencies, reserves or rolling holds, refunds, and partial payouts.
