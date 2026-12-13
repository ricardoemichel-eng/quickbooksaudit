# Internal audit

`get_audit_review` runs read-only audit checks over a period and returns findings ranked by severity, each with the documents involved (`txnId` works with `open_in_quickbooks`). The full specification, in French, is [AUDIT-SPEC.md](AUDIT-SPEC.md).

Run audits with the [audit lock](GUIDE.md#audit-lock) (`--audit-lock`): the server can then only read, whatever else is configured.

## Checks (phase 1)

| Check | Finds | Severity | Data |
|---|---|---|---|
| `audit_trail_disabled` | The audit trail preference is off, so earlier versions of transactions are not kept | high | current |
| `closed_period_changes` | No closing date set (high); entries dated on or before the closing date that were created (high) or only modified (medium) during the period | high / medium | historical |
| `suspense_accounts` | Undeposited Funds, Opening Balance Equity, Uncategorized, Ask My Accountant and French equivalents not at zero | high | trial balance at `to` |
| `negative_balances` | Bank and other asset accounts with a credit balance (accumulated depreciation excluded) | medium | trial balance at `to` |
| `duplicates` | Vendor bills with the same vendor and the same non-empty reference number, compared with the 12 months before the period | high | historical |
| `deleted_transactions` | Transactions deleted during the period (QuickBooks keeps no amount for them) | medium | historical |
| `round_amounts` | Amounts of 1,000 or more that are multiples of 100 | medium | historical |

Balances always come from reports dated at the period end, never from list balances (which are today's). Each finding says which: `as_of` and `data_basis`.

A check that cannot run (for example a report QuickBooks refuses) is listed in `checks_skipped` with the reason; the others still run.

## Not yet validated on a real company file

- Trial balance column names (`Debit` / `Credit`) across QuickBooks versions.
- Whether applying a payment to an old invoice changes the invoice's `TimeModified` (if so, `closed_period_changes` reports it as medium, never high).

## Example

> "Audit November 2026 and explain the high findings."

```json
{ "from": "2026-11-01", "to": "2026-11-30" }
```
