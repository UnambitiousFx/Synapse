# [Bug]: Generated RegisterGroup names internal event types of referenced assemblies

**Severity:** High
**Area:** Source Generator
**Discovered on:** `main` (reported as issue #251), .NET 10
**Status:** ✅ **Resolved** on `fix/251-inaccessible-event-types` — see [Resolution](#resolution).

> **TL;DR.** The generator emitted `typeof(...)` for every event and event handler of the referenced assemblies, internal ones included, so `RegisterGroup.g.cs` did not compile (CS0122) in a project referencing a module with an internal event handler; types the compilation cannot access are now left out.

---

## Describe the bug

When a referenced assembly contains an `internal` event handler or event, the `RegisterGroup` generated for the
referencing project does not compile. Keeping handlers `internal` is a common way to hide a module's
implementation, so one such handler stops every project that references the module from using the generator.

---

## Steps to reproduce

1. Create a `Catalog` class library with a public event and an `internal` handler for it.
2. Reference it from a `Shop` project that also uses `UnambitiousFx.Synapse.Generator`.
3. Build.

---

## Expected behavior

The build succeeds. The types the compilation cannot access are left out; the module's own `RegisterGroup` already
registers and preserves them.

## Actual behavior

```
RegisterGroup.g.cs: error CS0122: 'IndexBook' is inaccessible due to its protection level
```

---

## Code sample

```csharp
// Catalog.dll
public sealed record BookAdded(string Title) : IEvent;

[EventHandler<BookAdded>]
internal sealed class IndexBook : IEventHandler<BookAdded>
{
    public ValueTask<Result> HandleAsync(BookAdded @event, CancellationToken ct = default)
        => ValueTask.FromResult(Result.Success());
}

// Shop.csproj references Catalog.csproj and the generator: CS0122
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

`EventInfoSymbolVisitor` (`src/Synapse.Generator/SynapseGenerator.cs`) walks the global namespace of the
compilation, which includes every referenced assembly, and collected types without checking their accessibility.

### Resolution

The visitor now skips a type when `Compilation.IsSymbolAccessibleWithin` says the current assembly cannot name it.
That covers internal handlers, internal events and public types nested in an internal one. Internal types exposed
through `InternalsVisibleTo` are still emitted.

**Verification.** `EventInfo_InternalTypesInReferencedAssembly_EmittedOnlyWhenAccessible` compiles the generated code
against a referenced assembly, with and without `InternalsVisibleTo`.
