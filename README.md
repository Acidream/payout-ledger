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

- One currency. Amounts are `decimal`, never `double`; fees are rounded to cents.
- Postings are signed: debits positive, credits negative. Every journal entry sums to zero and is never changed. A balance is debits minus credits: cash is positive, what the platform owes merchants is negative.
- Every entry has an idempotency key (`capture:pay_1`, `payout:po_1`...) with a unique index, so retried webhooks post once.
- Every use case runs in one transaction, and two concurrency rules keep parallel use cases correct (written into `IPaymentsStore`):
  - **Balances are locked.** `LockBalanceAsync` reads the row `WITH (UPDLOCK, HOLDLOCK)` and holds it until commit, so two payouts cannot both read the same balance. `ReadBalanceAsync` takes no lock and is only for showing a balance.
  - **Payments, payouts and chargebacks are versioned.** They are read without a lock but carry a `rowversion` column, so if confirm and fail of one payout (or two chargebacks on one payment, or win and lose of one chargeback) run at once, the second to save gets a concurrency conflict.
- A unit that loses a race (a version conflict, a deadlock, or the same webhook inserting the same payment twice at once) is rolled back and run again from the start. On the second run it sees the winner's change: the idempotency checks make it a no-op, or a domain rule refuses it. `ConcurrencyTests` forces each of these races.
- A payout takes the whole available balance, and only if it is at least the minimum.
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

Money columns are `decimal(19,4)`. `Payments`, `Payouts`, `Chargebacks`, `JournalEntries` (unique `IdempotencyKey`), `Postings` (one row per line of an entry) and `AccountBalances` (running balance per account, updated in the same transaction as the entry).

Solid lines are foreign keys (cascade delete). Dotted lines are kept by convention only: a journal entry's `IdempotencyKey` names the row it posts for (`capture:{Id}`, `settle:{Id}`, `payout:{Id}`, `payout-paid:{Id}`, `payout-failed:{Id}`, `chargeback:{Id}`, `chargeback-won:{Id}`), and a posting's `Account` is the key of its balance row. There is no merchants table: `MerchantId` is text, and a merchant's money is in the accounts `merchant:{id}:pending` and `merchant:{id}:available`.

```mermaid
erDiagram
    Payments ||--o{ Chargebacks : "disputed by"
    JournalEntries ||--|{ Postings : "2+ lines"
    Postings }o..|| AccountBalances : "sum into"
    Payments ||..o{ JournalEntries : "capture, settle"
    Payouts ||..o{ JournalEntries : "payout, paid, failed"
    Chargebacks ||..o{ JournalEntries : "chargeback, won"

    Payments {
        nvarchar Id PK
        nvarchar MerchantId
        decimal Gross
        decimal Fee
        bit Settled
        decimal Disputed
        rowversion Version
    }
    Chargebacks {
        nvarchar Id PK
        nvarchar PaymentId FK
        nvarchar MerchantId
        decimal Amount
        decimal Fee
        nvarchar Status "Open, Won, Lost"
        rowversion Version
    }
    Payouts {
        nvarchar Id PK
        nvarchar MerchantId
        decimal Amount
        nvarchar Status "InTransit, Paid, Failed"
        rowversion Version
    }
    JournalEntries {
        bigint Sequence PK "identity"
        nvarchar IdempotencyKey UK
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
