# DR-026 A bank login's History shows the bank's payments and card activity

**Status:** Accepted. Recorded on 2026-12-21, with the change.
**Owner:** Ismail Aslan.
**Related:** DR-025 (the audit entry for the opening balance).

## Context

The History page lists the payments and the other activity of the signed-in user's own accounts. A bank login
owns only the bank's own account, which no payment touches, so its History was always empty. The payments of
the bank's customers were only on the Bank page (latest 50), and card activity such as a card being added was
not shown to the bank at all. The owner found this on 2026-12-21 while testing the demo as a bank login.

## Decision

For a bank login only, History shows:

- **Payments:** the payments of every account held at that bank. Direction and names are worked out from the
  bank's accounts, so a payment between two customers of the bank reads as "Moved".
- **Other activity:** the card entries (added, paused, resumed, deleted, blocked, unblocked, confirmed,
  rejected) on accounts held at that bank, together with the entries the bank login caused itself.

- **Payment flow:** a bank login can open "How it was processed" for any payment where either account is held
  at its bank. Everyone else keeps the old rule (an admin, or the owner of either account); any other caller
  still gets the same "Payment not found" answer.
- **Filter chip:** the bank's own account (the "Settlement" account) is no longer shown as a filter chip. No
  payment ever touches that account, so the chip always led to an empty list.

- **Account chip for everyone:** when a person has only one account, the account chip is hidden, because it
  showed the same list as All and sat next to the card chip. With several accounts it is shown as before.
  (Owner decision, 2026-12-21: the account chip is not useful, the card chip is.)

Individuals and merchants see no other change: their History still covers only their own accounts and actions.
Two labels, "Card confirmed" and "Card rejected", were added to the activity list.

Options considered: the owner's reason is that a bank would expect to see its payments and card activity under
History. The alternative of leaving History as it was and pointing a bank login to the Bank page was offered
and not chosen.

## Consequences

- `GET /api/transactions/recent` and `GET /api/audit/entries` decide by role: a bank login is scoped by the
  bank id of its own bank account; any other role is scoped as before.
- A bank login with no linked bank account falls back to its own accounts and sees nothing, as before.
- The card entries a bank sees are only those whose account is held at its bank. Other entries on those
  accounts (PIN, password, contact changes) are not shown to it.
- The bank's buttons on the profile page are disabled in the screen only; that is unchanged.

## Evidence

- The change is in `TransactionEndpoints.cs`, `AuditEndpoints.cs`, `PlatformEndpoints.cs` (the trace) and `History.razor`.
- The flow-access gap was found by the owner on 2026-12-21: "How it was processed" showed "Payment not found" for a bank login.
- Not built or run by the author of the change (no .NET in that environment); no test was added. The owner is
  to check it by signing in as a bank login on the deployed demo.
