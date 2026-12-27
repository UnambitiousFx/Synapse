# [Bug]: SQL Server outbox claims fail on a serializable connection

**Severity:** High
**Area:** Outbox
**Discovered on:** `fix/outbox-discard-committed-events` (PR #277), SQL Server tests in CI
**Status:** ✅ **Resolved** on `fix/sqlserver-claim-isolation` — see [Resolution](#resolution).

> **TL;DR.** The ADO.NET outbox storage could not claim entries on SQL Server when the pool handed it a connection last used by a serializable transaction; the claim now sets its own isolation level.

---

## Describe the bug

`AdoNetEventOutboxStorage` claims entries on SQL Server with the `READPAST` hint, which SQL Server only accepts under
`READ COMMITTED` or `REPEATABLE READ`. A pooled connection keeps the isolation level of the last transaction that used
it, and `TransactionScope` is serializable by default. PostgreSQL is not affected.

---

## Steps to reproduce

1. Use the ADO.NET outbox storage on SQL Server.
2. Commit a serializable transaction, for example a `TransactionScope` with default options.
3. Let the dispatcher, or `CommitAsync`, claim entries on the same pooled connection.

---

## Expected behavior

The pending entries are claimed and dispatched.

---

## Actual behavior

```
SqlException: You can only specify the READPAST lock in the READ COMMITTED or REPEATABLE READ isolation levels.
```

No entry is claimed for as long as the pool hands out such a connection.

---

## Code sample

```csharp
using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) // serializable
{
    await SaveOrderAsync();
    scope.Complete();
}

await outboxCommit.CommitAsync(ct); // throws when it gets the same pooled connection
```

---

## Library version

3.13.0

## .NET version

.NET 8 to 11

## Operating system

Ubuntu (CI)

---

## Additional context

### Root cause

The claim relied on the connection being at the default isolation level, which the connection pool does not restore.

### Resolution

The SQL Server claim starts with `SET TRANSACTION ISOLATION LEVEL READ COMMITTED`.

**Verification.** `ClaimPendingEventsAsync_OnAPooledConnectionLeftInSerializable_ClaimsTheEntry` runs on SQL Server and
PostgreSQL in CI. On SQL Server it failed with the error above before the fix, on every target framework.
