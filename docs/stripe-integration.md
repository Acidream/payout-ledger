# Stripe integration

Status: built on 2026-12-17. Agreed the same day. Covered by fast tests against a fake Stripe; the run against real Stripe test mode (`STRIPE_TEST_SECRET_KEY`) has not been run yet.

Where the build differs from this design:
- Test payments use `pm_card_bypassPending` rather than `pm_card_visa`, so the money is available at once and a test run can settle and pay out without waiting for Stripe's schedule. Another test card can be passed instead (e.g. `pm_card_createDispute`).
- Reconciliation reads a new account's events from a configurable window (`FirstReplayWindow`, 1 day), not all 30 days Stripe keeps, so a reused test account's old events are not replayed.
- The payout job starts hourly; payout ids name the merchant and the day (`po_{acct_…}_{yyyyMMdd}`), so each merchant is still paid at most once a day. The merchant is named by their Stripe account, not by their row's id: a new database counts rows from 1 again, while Stripe still knows the old one's payouts.
- Payout ids made by hand (endpoint or command) are `po_manual_…`.

This connects the payout ledger to Stripe so that real (test-mode) payments, disputes and payouts drive it. Stripe moves the money. The ledger stays the platform's book of record: it decides when merchants are paid and how much, and it is reconciled against Stripe.

## Scope

- **Stripe test mode only.** The sample runs end to end against Stripe's test mode with real API calls and webhooks. The host refuses to start with a live key (`sk_live_…`).
- **One currency**, set in configuration (for example EUR). An event in any other currency is refused and recorded (see [Webhook responses](#webhook-responses)).
- **Still out of scope:** refunds, multiple currencies, EF Core migrations, onboarding forms for real merchants, and running the jobs on more than one instance.

## Stripe model

| Decision | Choice | Why |
|---|---|---|
| Product | Stripe **Connect** | The ledger models a marketplace: merchants, their balances, payouts, chargebacks charged to the merchant. |
| Account type | **Custom** connected accounts | The platform controls onboarding and payouts completely. |
| Charge type | **Separate charges and transfers** | The charge lands in the platform's balance and stays there until the ledger decides to pay out. With destination or direct charges, Stripe would already have given the merchant their money, and the ledger's payout rules (minimum, paying back a negative balance first) would only describe what Stripe did. |
| Payout schedule of connected accounts | **Manual** | The platform starts every payout to a merchant's bank. |

The platform account's own payout schedule must be manual too. Its balance holds the merchants' money until they are paid, and [Stripe warns](https://docs.stripe.com/connect/separate-charges-and-transfers) that automatic payouts can interfere with transfers that name no charge (`source_transaction`), as these do. What the platform takes out for itself is posted by hand (see [Corrections](#corrections)).

With separate charges and transfers and Custom accounts, the platform pays Stripe's fees and carries the losses on disputes and negative balances. The ledger already models a merchant who owes the platform money; Stripe's fees become a new expense account (see [Postings](#postings)).

## Ids

| Ledger | Stripe id used as its `ExternalId` |
|---|---|
| Merchant | Connected account id, `acct_…` |
| Payment | PaymentIntent id, `pi_…` |
| Chargeback | Dispute id, `dp_…` |
| Payout | Chosen by the platform when the payout is created. The idempotency keys of the Transfer and Payout calls are made from it. |

Every PaymentIntent is created with `metadata[merchant] = acct_…` and `transfer_group = pi_…`. A capture with no merchant or an unknown one is refused and recorded.

## Merchants

A new table, `Merchants`:

| Column | Type | Notes |
|---|---|---|
| `Id` | `bigint` | From a HiLo sequence, like the other tables. |
| `ExternalId` | `nvarchar(64)`, unique | `acct_…` |
| `PayoutsEnabled` | `bit` | True only when Stripe says the account can receive transfers and payouts. |
| `Version` | `rowversion` | Like the other rows that are read without a lock. |

- `Payments`, `Payouts` and `Chargebacks` hold `MerchantId` as a `bigint` foreign key to `Merchants.Id`, replacing today's text column.
- Ledger accounts are named by the internal id: `merchant:42:pending`, `merchant:42:available`.
- Use cases still take the `acct_…` id from callers and look the merchant up.
- A new use case, `RegisterMerchantAsync`, adds a merchant without calling Stripe. Onboarding calls it after it creates the Stripe account. The offline demo and the tests call it directly.

**Onboarding.** A command creates a Custom account through the API, filled with Stripe's test-mode values: test identity, test bank details for the account's country, terms of service accepted by the platform. It then registers the merchant. A real platform would need Stripe's embedded onboarding component or its own forms instead; the README says so.

**Account state.** On `account.updated` the handler ignores the payload, fetches the account from Stripe and sets `PayoutsEnabled` from it. These events can arrive out of order, so an old payload must never switch payouts back on.

## Inbound: Stripe events

The web host has two webhook routes, each checking Stripe's signature with its own secret:

- `/stripe/webhooks`: events on the platform's account
- `/stripe/connect-webhooks`: events on connected accounts

| Stripe event | Route | Ledger action |
|---|---|---|
| `payment_intent.succeeded` | platform | Fetch the latest charge with `balance_transaction` expanded, then `RecordCaptureAsync` with Stripe's fee and `available_on`. The fetch happens outside the ledger transaction. |
| *(no event: a job)* | | When `available_on` has passed: `SettleAsync`. |
| `charge.dispute.funds_withdrawn` | platform | `OpenChargebackAsync`, with the amount and Stripe's dispute fee from the dispute's balance transactions. |
| `charge.dispute.funds_reinstated` | platform | `WinChargebackAsync`, with any fee Stripe returns taken from the balance transaction. |
| `charge.dispute.closed`, status `lost` | platform | `LoseChargebackAsync` |
| `charge.refunded` | platform | Refused and recorded: refunds are out of scope. Reconciliation flags them. |
| `account.updated` | connect | Fetch the account and update `PayoutsEnabled`. |
| `payout.paid` | connect | `ConfirmPayoutAsync`, unless the ledger has failed the payout already: Stripe's failure is final, so a late `payout.paid` is ignored. |
| `payout.failed` | connect | Reverse the Transfer through the outbox, then `FailPayoutAsync`. Also after `payout.paid`: a bank can send a payout back days after Stripe called it paid, and the ledger then posts a return. |
| anything else | either | Ignored, answered with 200. |

Disputes that take no money (inquiries, early fraud warnings) post nothing, because chargebacks follow the funds events.

### Webhook responses

Stripe retries any delivery that doesn't get a 2xx response, for up to 3 days, and doesn't guarantee order.

| Outcome | Response | Why |
|---|---|---|
| Posted, or already posted | 200 | The ledger is idempotent per operation and row. |
| `NotFoundException`: something the event refers to isn't known yet | 500 | Stripe retries later, after the event it depends on has arrived. |
| `DomainException`: a business rule refuses it, or `StripeRefusedException`: Stripe refuses a request the handler makes | 200, and the event goes in `StripeEventIssues` | A retry would never succeed. Reconciliation retries it after the cause is fixed. |
| Event type not handled | 200 | |
| Missing or bad signature | 400 | |

`StripeEventIssues`: event id (unique), type, reason, payload, received time, resolved time.

## Postings

Stripe's fees on the platform are posted to a new account, `platform:processor_fees`, so the ledger's cash matches the platform's Stripe balance. Our own `FeeSchedule` stays what the *merchant* pays.

| Event | Debit | Credit |
|---|---|---|
| Capture | cash (gross − Stripe fee), processor fees (Stripe fee) | merchant pending (net), fee revenue (our fee) |
| Settle | merchant pending | merchant available |
| Payout created | merchant available | payouts in transit |
| Payout paid | payouts in transit | cash |
| Payout failed | payouts in transit | merchant available |
| Payout returned (failed after it was paid) | cash | merchant available |
| Chargeback opened | merchant available (amount + our chargeback fee), processor fees (Stripe's dispute fee) | cash (amount + Stripe's dispute fee), fee revenue (our chargeback fee) |
| Chargeback won | cash (amount + any fee Stripe returns) | merchant available (amount), processor fees (fee Stripe returns) |

### Corrections

What no event covers is posted by a person with `RecordAdjustmentAsync` (the `adjust` command): an amount, the account to debit, the account to credit, a reason, and an id of its own, so entering it twice posts it once. For example:

| Cause | Debit | Credit |
|---|---|---|
| A Stripe fee not tied to a charge or dispute | processor fees | cash |
| The platform takes out what it earned | `platform:bank` | cash |
| A refund made in Stripe's dashboard | merchant available | cash |

## Outbound: payouts

**Starting payouts.** A daily job calls `CreatePayoutAsync` for every merchant with `PayoutsEnabled`. A manual endpoint does the same for one merchant, for the demo. A restricted merchant's balance waits until Stripe enables payouts again.

**Outbox.** `InTransactionAsync` may run its work several times, and a call to Stripe can't be rolled back, so use cases never call Stripe themselves:

- A payout use case writes its Stripe instructions to an `Outbox` table, in the same transaction as its journal entry.
- A background worker carries them out after commit, with an `Idempotency-Key` made from the payout's id. Stripe forgets a key after 24 hours and takes a later request with it as new, while an instruction can be retried later than that (reconciliation requeues one that gave up). So before making a Transfer or a Payout the worker looks for one already made for the payout: the Transfer by its `transfer_group`, the Payout by its `metadata[ledger_payout]` among those made since the ledger's payout. A transfer found under the payout's id but to another account, or of another amount, is not this payout's: it is left alone, and the payout is failed.
- Application has one port for writing instructions; Infrastructure implements it.

| Ledger step | Outbox instructions |
|---|---|
| Payout created | 1. Transfer the amount to the merchant's account (`transfer_group` = payout id). 2. Create a Payout of that amount on the merchant's account. |
| `payout.failed` | Reverse the Transfer (the money returns from the merchant's Stripe balance to the platform), then `FailPayoutAsync`. |

**Errors.**
- **Temporary** (network, 5xx, rate limit): retry with backoff, using the same idempotency key, and looking first for what an earlier attempt made. An API key that is wrong, expired or lacks a permission (401, 403) counts as temporary: it says nothing about the request, and is put right in the settings. A 403 `account_invalid` does not: the platform may no longer act for that account.
- **Permanent** (invalid request, not enough platform balance, account can't receive transfers): mark the instruction failed and call `FailPayoutAsync`, which returns the money to the merchant's available balance. If Stripe refuses the Payout and then also refuses to reverse the Transfer, the money is on the merchant's Stripe balance: the payout stays in transit, so it is not paid again, and reconciliation reports it and requeues it every run.
- Stripe stores a refusal under its idempotency key and gives it again for 24 hours, even once its cause is gone. So an instruction tried again after a refusal uses new keys; after a temporary error it keeps them, as Stripe may have done what was asked.
- A transfer that was taken back already, by an earlier attempt or by hand in Stripe's dashboard, and from which no payout was made: the payout is failed.
- Before sending, the worker checks the payout is still in transit in the ledger. One the ledger has failed already (its money is back in the merchant's available balance) is not sent.

## Reconciliation

Runs as an hourly job, and as a command:

1. **Replay missed events.** Read Stripe's Events API from the last stored cursor, which is saved on an account's first run even if it has no events yet (Stripe keeps 30 days of events), and run each event through the same handlers as the webhooks. Events already posted do nothing. An event about something not known yet stops the account's replay there, to keep events in order, unless it happened more than an hour ago (`ParkWaitingEventsAfter`): then it is kept in `StripeEventIssues` and the replay goes on past it.
2. **Requeue given-up instructions.** Outbox instructions that stopped retrying are set to pending again; the worker looks for what an earlier attempt made before making it. A `Return` Stripe refused, and a refused `Send` whose payout is still in transit, are reported as differences and requeued too, every run until they work: the money is still on the merchant's Stripe balance, or held up in transit, and no other step would notice.
3. **Resolve stuck payouts.** For each payout in transit for more than 3 days, fetch the Transfer and Payout from Stripe and confirm or fail the payout to match. One whose transfer was taken back, with no payout made from it, is failed. Payouts in transit for less are left to the webhooks and the outbox.
4. **Retry recorded issues.** Run unresolved `StripeEventIssues` through their handlers again, and mark them resolved once they post. Refunds are among them, as `charge.refunded` is always refused.
5. **Check** every stored balance against the sum of its postings, and report any that differs.
6. **Compare** ledger cash against the platform's Stripe balance (available + pending), less what Stripe shows as transferred, and not reversed, for payouts the ledger has in transit.

Each step, and each account's replay, runs on its own: one that fails is reported and the run goes on with the next.

Differences that are still left are **reported and logged as errors, never posted**. An entry posted on a guess makes the books agree and hides the bug. A person posts the correction once they know the cause (see [Corrections](#corrections)).

## Projects

```
src/PayoutLedger.Domain          unchanged rules; Merchant entity; processor fees in postings. No Stripe.
src/PayoutLedger.Application     RegisterMerchantAsync, the outbox port, use cases taking Stripe's fees.
src/PayoutLedger.Infrastructure  Merchants, Adjustments, Outbox and StripeEventIssues tables.
src/PayoutLedger.Stripe          Stripe.net, event handlers, outbox worker, settle/payout/reconciliation jobs.
src/PayoutLedger.Web             ASP.NET Core minimal API: the two webhook routes, payout endpoint, commands.
```

Dependencies still point inwards: Stripe and Web → Infrastructure → Application → Domain.

- Jobs are `BackgroundService`s on a `PeriodicTimer`. Only one host instance runs them; they are idempotent, but nothing coordinates several instances.
- The existing offline demo stays as it is, apart from registering its merchant first.

## Configuration

| Setting | Source |
|---|---|
| Stripe secret key (`sk_test_…` only) | `dotnet user-secrets` in development, environment variables otherwise |
| Platform webhook signing secret | same |
| Connect webhook signing secret | same |
| Ledger currency | configuration |

Locally, `stripe listen --forward-to` (Stripe CLI) delivers events to both routes.

## Tests

- **Always run, no Stripe needed:** event handlers, outbox worker and jobs against a fake Stripe gateway and recorded webhook payloads, on the existing per-test SQL Server database.
- **Only when `STRIPE_TEST_SECRET_KEY` is set:** an end-to-end suite against Stripe test mode: onboard, pay with `pm_card_visa`, settle, pay out, dispute, reconcile.

`dotnet test` keeps working offline.
