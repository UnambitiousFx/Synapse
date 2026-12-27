# [Bug]: Discard on failure drops committed outbox events

**Severity:** High
**Area:** Outbox
**Discovered on:** `main` (3.13.0), .NET 10
**Status:** ✅ **Resolved** on `fix/outbox-discard-committed-events` — see [Resolution](#resolution).

> **TL;DR.** With the EF Core or ADO.NET outbox storage, `OutboxDiscardOnFailureBehavior` took back events whose transaction had committed, and with EF Core it also saved the application's unsaved changes; events stored in a transaction are now left to that transaction, and discarding no longer calls `SaveChangesAsync`.

---

## Describe the bug

`OutboxDiscardOnFailureBehavior` is opt-in and takes back the outbox events of a request that fails. The documentation
said it does nothing with a transactional storage. `EfCoreEventOutboxStorage` and `AdoNetEventOutboxStorage` implement
`IDiscardableOutboxStorage` though, and discarded every pending event the scope had stored, committed or not.

Applications that do not use this behavior, or `IOutboxDiscard`, are not affected.

---

## Steps to reproduce

1. Use the EF Core or ADO.NET outbox storage and register `OutboxDiscardOnFailureBehavior`.
2. In a handler, emit an event in a transaction and commit it.
3. Return a failure from a later step of the same handler.

---

## Expected behavior

The event is dispatched: the data it announces is in the database.

---

## Actual behavior

- The event is marked as discarded and never dispatched, while the data stays committed.
- With EF Core, discarding called `SaveChangesAsync` on the application's `DbContext`, so changes the failed request had
  tracked but never saved were written to the database, even after a rollback.

---

## Code sample

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);
db.Orders.Add(order);
await db.SaveChangesAsync(ct);
await emitter.EmitAsync(new OrderPlaced(order.Id), EmitMode.Outbox, ct);
await transaction.CommitAsync(ct);

return Result.Failure("a later step failed"); // the order exists, OrderPlaced is never dispatched
```

---

## Library version

3.13.0

## .NET version

.NET 10

## Operating system

macOS

---

## Additional context

### Root cause

Both storages remembered every event they stored for `DiscardAsync`, without recording whether it was stored in a
transaction. The EF Core one then updated the rows through the change tracker of the shared `DbContext`.

### Resolution

- An event stored in a transaction (the `DbContext`'s own, the one enlisted in `AdoNetOutboxTransaction`, or an ambient
  `TransactionScope`) is no longer remembered for discarding. The DynamoDB storage already followed this rule.
- An event stored outside any transaction is still taken back when the request fails. So is one stored under a
  `TransactionScope` that aborted, in case the connection had not enlisted in it and the row survived.
- The EF Core storage discards with `ExecuteUpdateAsync`, which does not touch the application's changes.

**Verification.** New tests in `EfCoreEventOutboxStorageTransactionTests` (SQLite) and `AdoNetEventOutboxStorageTests`
(PostgreSQL) fail before the fix and pass after it. The ADO.NET ones also run on SQL Server in CI.
