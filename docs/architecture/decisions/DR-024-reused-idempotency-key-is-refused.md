# DR-024 Reused idempotency key is refused

**Status:** Accepted. Recorded on 2026-12-06, after the decision was built.
**Owner:** Ismail Aslan.
**Change request:** CR-024.
**Amends:** DR-016 (Idempotency by a unique key).

## Context

DR-016 made a repeated key return the stored result. That check looked only at the key. A request that reused
an existing key with a different amount or destination was answered with the old payment, with a success
status, so a client could believe the new request had been handled when it had not. Nothing was charged
twice; the fault was a wrong answer.

## Decision

When a key already belongs to a transaction, the stored transaction's amount and destination account are
compared with the request. The ownership check still comes first, so someone who does not own the
transaction learns nothing about it (403, as before). A mismatch throws `IdempotencyKeyReusedException`,
which the endpoint answers with 422 and the message "This idempotency key was already used for a different
payment. Use a new key for a new payment." A matching repeat is answered as before: the stored payment, no
second debit. This applies to the first lookup and to the case where two requests race and the loser reads
the winner's row.

## Consequences

- No new column, table or migration: the comparison uses the amount and destination already stored on the
  transaction. A stored request hash was considered and not needed for these two fields.
- The source card is not compared. A key reused with the same amount and destination but another card still
  returns the old payment. Comparing it would mean resolving the card token on every replay.
- The two-step payment (pending payment, then PIN) is covered: both paths end in the same service call.

## Evidence

- Commit `b17b207` (the change) and `08d1d6c` (the test), on main.
- `PaymentFlowEndpointTests.ASentAgainKey_ReturnsTheSamePayment_ButADifferentAmountOnTheSameKeyIsRefused`:
  a payment of 10 (201, balance 100 to 90); the same request again (201, same transaction id, balance 90);
  the same key with 500 (422, no balance moves).
- CI green on main after the change: 246 tests. An earlier run of the same commit failed on four Gateway
  database timeouts and passed when re-run.
- Not covered by a test: a different destination account on the same key.
- Not tried on the deployed services.
