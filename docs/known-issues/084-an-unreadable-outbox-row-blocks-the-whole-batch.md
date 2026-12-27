# [Bug]: An unreadable outbox row blocks the whole batch

**Severity:** High
**Area:** Outbox
**Discovered on:** `main` (point 4 of issue #252), .NET 10
**Status:** ✅ **Resolved** on `fix/252-unreadable-outbox-row` — see [Resolution](#resolution).

> **TL;DR.** One row that could not be rehydrated made the EF Core and ADO.NET outbox storages throw for every pending entry; it is now dead-lettered with its reason and the rest of the batch is dispatched.

---

## Describe the bug

`EfCoreEventOutboxStorage` and `AdoNetEventOutboxStorage` rebuild each event from its stored type name and JSON. When
that failed for one row, `GetPendingEventsAsync` and `ClaimPendingEventsAsync` failed as a whole. The documentation
described part of this as a limitation.

---

## Steps to reproduce

1. Store two events in the outbox.
2. Rename the type of the first one, or edit its `EventType` to a type that does not exist.
3. Let the dispatcher run, or call `CommitAsync`.

---

## Expected behavior

The second event is dispatched. The first one is moved to the dead-letter queue with the reason.

## Actual behavior

```
FileNotFoundException: Could not load file or assembly 'Gone.Assembly, Culture=neutral, PublicKeyToken=null'.
```

Nothing is dispatched. The claim has already leased the rows, so they stay hidden until the lease expires, then the
same failure happens again. No attempt is recorded and nothing is dead-lettered. If such a row was in the dead-letter
queue, `GetDeadLetterEventsAsync` threw too and hid the whole queue.

---

## Code sample

```csharp
await emitter.EmitAsync(new OrderShipped(id), EmitMode.Outbox, ct);
// Deploy a version in which OrderShipped was renamed, then:
await outboxCommit.CommitAsync(ct); // throws, whatever else is pending
```

---

## Library version

3.6.4

## .NET version

.NET 10

## Operating system

macOS

---

## Additional context

### Root cause

Both storages mapped the rows with a `ToOutboxEntry` that threw, called on every row of the batch. A payload of JSON
`null` was hidden by a null-forgiving operator and gave an entry without an event.

### Resolution

- Each row is read on its own. One that cannot be read is dead-lettered with a reason naming the cause (type not
  resolved, not an `IEvent`, payload, headers), and logged as an error. Its attempt is recorded.
- A claim limited by `BatchSize` is topped up when it met unreadable rows, so they do not delay the readable ones until
  the next poll.
- The update only applies while the row is pending and still held by the claim that read it, so a row that another
  process has taken or completed is left alone. With EF Core it does not go through `SaveChangesAsync`, so the
  application's unsaved changes stay unsaved.
- `GetDeadLetterEventsAsync` returns the readable entries and logs a warning for each one it leaves out.
  `GetDeadLetterCountAsync` still counts them all.
- Database errors and cancellations are still propagated.

**Verification.** `EfCoreEventOutboxStorageUnreadableRowTests` (SQLite) and new cases in `AdoNetEventOutboxStorageTests`
(PostgreSQL and SQL Server, when a connection string is provided): each cause mixed with readable rows, the dead-letter
list, a row claimed or completed by another process, cancellation and database failure.
