# [Bug]: A second AddSynapse call discards the first one's registrations

**Severity:** High
**Area:** Core DI
**Discovered on:** `main` (reported as issue #250), .NET 10
**Status:** ✅ **Resolved** on `fix/250-merge-addsynapse-calls` — see [Resolution](#resolution).

> **TL;DR.** A second `AddSynapse` call replaced the request, void request and stream dispatchers of the first one, threw on an event both calls knew, and reset the outbox storage, publishing mode, orchestrator and context factory to their defaults; the handlers of every call are now merged and a setting only changes when a call sets it explicitly.

---

## Describe the bug

Calling `AddSynapse` more than once on the same `IServiceCollection`, as modules that register themselves do, did not
merge the registrations. Nothing reported it at build time or at start-up.

---

## Steps to reproduce

1. Call `AddSynapse` once per module, each call with its own register group.
2. Invoke a request handled in the first module.
3. Resolve `IEmitter` when both groups know the same event.
4. Set the outbox storage in the first call only, then resolve `IEventOutboxStorage`.

---

## Expected behavior

Every handler can be reached, an event known to several groups is registered once, and a call that does not mention a
setting leaves it alone.

## Actual behavior

- Step 2: `InvalidOperationException: No handler registered for request type 'CountBooks'.`
- Step 3: `ArgumentException: An item with the same key has already been added.`
- Step 4: the in-memory storage, so pending events are lost on restart.

---

## Code sample

```csharp
services.AddSynapse(cfg => cfg.AddRegisterGroup(new Catalog.RegisterGroup())
    .SetEventOutboxStorage<MyDurableStorage>());
services.AddSynapse(cfg => cfg.AddRegisterGroup(new Shop.RegisterGroup()));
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

`SynapseConfig.Apply` (`src/Synapse/SynapseConfig.cs`) assigned the dispatcher dictionaries in
`Configure<InvokerOptions>`, merged the event dispatchers with `Concat(...).ToDictionary(...)`, and always registered
its settings, defaults included. The last registration wins in the container. The pipeline probes behind
`Describe(Type)` and `ValidateSynapse` also came from the last call only.

### Resolution

- Dispatchers are merged key by key; the first one stays for a type known to several calls.
- The outbox storage, event orchestrator and context factory defaults are registered with `TryAdd`, and the publishing
  mode is configured only when set. The last explicit value wins. As a consequence, one of these services registered
  in the container before `AddSynapse` is now kept instead of being replaced by the default.
- `DisableInMemoryOutboxProductionWarning()` applies whichever call makes it.
- The registry behind `Describe(Type)` and `ValidateSynapse` covers every call.

Registering the same group in two calls still registers its event handlers twice.

**Verification.** `MultipleAddSynapseTests` covers requests, void requests, streams, a shared event, the pipeline
descriptions, and the settings in both call orders.
