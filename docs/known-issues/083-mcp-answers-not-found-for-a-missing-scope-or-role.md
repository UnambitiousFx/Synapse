# [Bug]: MCP: HideExistence answers NOT_FOUND for a missing scope or role

**Severity:** Medium
**Area:** Authorization
**Discovered on:** `main` (reported as issue #256), .NET 10
**Status:** ✅ **Resolved** on `fix/256-mcp-missing-scope` — see [Resolution](#resolution).

> **TL;DR.** With `HideExistence` on, `DefaultMcpFailurePolicy` answered `NOT_FOUND` for a missing scope or role, as for a denied resource, so an assistant searched for another identifier instead of reporting a missing permission; `Synapse.Authorization` now marks those two failures and the policy shows them.

---

## Describe the bug

With `HideExistence` on (the default), a tool call refused because of a missing scope or role is answered with
`NOT_FOUND`, even for a request that targets no item. Only a denied resource says anything about the existence of an
item.

---

## Steps to reproduce

1. Expose a command as an MCP tool, with the default options.
2. Call it with a principal that lacks the required scope.

---

## Expected behavior

`UNAUTHORIZED: Requires scope 'write'.` A denied or missing resource keeps the common `NOT_FOUND` answer.

## Actual behavior

```
NOT_FOUND: The requested item was not found.
```

---

## Code sample

```csharp
var policy = new DefaultMcpFailurePolicy(Options.Create(new SynapseMcpOptions()));

policy.ToToolError(new UnauthorizedFailure("Requires scope 'write'."));
// NOT_FOUND: The requested item was not found.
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

`DefaultMcpFailurePolicy` hid every `UnauthorizedFailure`, and `Synapse.Authorization` uses that type for a missing
scope, a missing role and a denied resource alike. The policy only receives the failure, so it could not tell them
apart.

### Resolution

`Synapse.Authorization` puts the `FailureMetadataKeys.MissingPermission` key (new, in `Synapse.Abstractions`) in the
metadata of the failures for a missing role or scope. The policy shows an `UnauthorizedFailure` that has it. Any other
one stays hidden, so the code sample above, which has no mark, still answers `NOT_FOUND`.

The role and scope checks run before the resource check, so the answer does not depend on the targeted item.

A failure built by `SynapseAuthorizationOptions.DenialFailure` has to carry the key itself, otherwise it stays hidden.

**Verification.** New cases in `DefaultMcpFailurePolicyTests` and `DenialFailureTests`.
