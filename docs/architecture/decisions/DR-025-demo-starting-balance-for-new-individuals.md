# DR-025 New individual accounts start with a USD 100 demo balance

**Status:** Accepted. Recorded on 2026-12-21, after the decision was built.
**Owner:** Ismail Aslan.
**Related:** DR-009 (demo limits).

## Context

A new individual account was created with a balance of 0. A person who signed up, requested a card and
opened Send money could not pay anything, which the owner found on 2026-12-21 while testing the demo as a new
user. Paysys holds no real money, so the starting balance is only a demo setting.

## Decision

A new individual account is created with USD 100. A merchant account still starts at 0. The amount is one
constant in `UserRegistrationService` (`IndividualStartingBalance`) and is written in the same save as the
user and the account.

Options considered: the owner's reason is that a new user should be able to pay straight away. No rejected
alternative was stated, and none is invented here.

## Consequences

- Only accounts created after the change get the 100. Accounts that already exist keep their balance.
- The demo limits in DR-009 are unchanged, including the 10,000 balance cap.
- The opening 100 is written to the audit chain as an `Account.DemoFunded` entry (amount 100, USD, to-account = the new
  account, actor = the new user), saved in the same transaction as the user and the account (owner decision, 2026-12-21).
  `UserRegistrationService` therefore takes `TransactionAuditLogService`; sign-up itself is still not audited (decision Q3).

## Evidence

- Commit `e6e406c` (the change), on main.
- Tried by the owner on the deployed demo on 2026-12-21: a new individual account showed a balance of 100 on
  Send money.
- Not built or run by the author of the change (no .NET in that environment); no test was added.
