# [Bug]: A rollback that fails hides the exception thrown by the handler

**Severity:** Medium
**Area:** Pipeline / CQRS
**Discovered on:** `main` (reported as issue #255), .NET 10
**Status:** ✅ **Resolved** on `fix/255-keep-handler-exception` — see [Resolution](#resolution).

> **TL;DR.** When a handler threw and the rollback failed too, `TransactionBehavior` let the rollback exception replace the handler's; the handler's exception now reaches the caller and the rollback failure is logged, and `EfCoreTransactionManager` refuses to commit a transaction in which a nested scope failed to roll back.

---

## Describe the bug

When a handler throws and the rollback fails as well, the caller only sees the rollback exception. The two often come
together: a dropped connection makes the query fail, then the rollback.

---

## Steps to reproduce

1. Register a transaction manager whose scope throws in `DisposeAsync`, as a broken connection does.
2. Send an `ITransactional` command whose handler throws.

---

## Expected behavior

The handler's exception reaches the caller and the rollback failure is logged. If the handler returned a failure
instead of throwing, the rollback exception still surfaces, since nothing else reports it.

## Actual behavior

```
IOException: rollback failed: connection lost
```

The exception thrown by the handler appears nowhere.

---

## Code sample

```csharp
public sealed class BrokenTransactionManager : ITransactionManager
{
    public ValueTask<ITransactionScope> BeginAsync(CancellationToken ct = default) => new(new Scope());

    private sealed class Scope : ITransactionScope
    {
        public ValueTask CommitAsync(CancellationToken ct = default) => default;
        public ValueTask DisposeAsync() => throw new IOException("rollback failed: connection lost");
    }
}
```

---

## Library version

3.6.2

## .NET version

.NET 10

## Operating system

macOS

---

## Additional context

### Root cause

`TransactionBehavior` (`src/Synapse/Pipelines/TransactionBehavior.cs`) relied on `await using`. When `DisposeAsync`
throws while another exception is unwinding, C# replaces the first one.

### Resolution

- The behavior disposes the scope itself. After an exception, from the handler or from the commit, a failing dispose
  is logged at Error level and the original exception is rethrown. After a returned failure, it still throws.
- A related case in `EfCoreTransactionManager`: when a nested scope fails to roll back to its savepoint, the enclosing
  scopes now refuse to commit with an `InvalidOperationException`, because writes that were meant to be undone may
  still be there. Rolling back an enclosing scope clears that state.

**Verification.** New cases in `TransactionBehaviorTests` (handler throws, commit throws, handler returns a failure)
and `EfCoreTransactionManagerTests` (nested rollback failure, with and without an enclosing rollback).
