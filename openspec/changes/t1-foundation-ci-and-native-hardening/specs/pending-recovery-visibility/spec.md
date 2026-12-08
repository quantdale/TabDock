## ADDED Requirements

### Requirement: Abandoning a rebound recovery transaction SHALL persist the rebind and preserve UpdatedUtc
`PendingRecoveryService.AbandonInterruptedTransaction` SHALL persist any pending `TransactionNeedsRebind` before calling `MarkResolved` so the sidecar ledger matches and retires the original transaction instead of leaving an unretirable duplicate. `MarkResolved` SHALL propagate `UpdatedUtc` on updated retired transactions, and ledger serialization SHALL reuse cached/source-generated `JsonSerializerOptions`.

#### Scenario: Abandoning a rebound transaction retires the pending file cleanly
- **WHEN** a legacy pending recovery entry has `TransactionNeedsRebind == true`, its target HWND is dead, and the operator abandons it
- **THEN** the rebind is persisted, the transaction is marked `Retired` with updated `UpdatedUtc`, and both the pending file and `.recovered` sidecar retire cleanly
