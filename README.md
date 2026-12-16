# Payout ledger sample (.NET 10)

A double-entry ledger for a marketplace: payments are captured and settled, merchants get paid out, and chargebacks pull money back.

```
src/PayoutLedger          Accounts, Ledger, PaymentsBook (the only writer; holds the one lock)
samples/PayoutLedger.Demo Walks through one merchant's month and prints the journal
tests/PayoutLedger.Tests  xUnit tests for the rules below
```

Run it:

```
dotnet run --project samples/PayoutLedger.Demo
dotnet test
```

## Rules

- One currency. Amounts are `decimal` (exact in .NET), never `double`; fees are rounded to cents.
- Postings are signed: debits positive, credits negative. Every journal entry sums to zero and is never changed. So a balance is debits minus credits: cash is positive, what the platform owes merchants is negative.
- Every entry has an idempotency key (`capture:pay_1`, `payout:po_1`...), so retried webhooks post once.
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

## Not in this sample

Storage (the ledger is in memory), multiple currencies, reserves or rolling holds, refunds, and partial payouts.
