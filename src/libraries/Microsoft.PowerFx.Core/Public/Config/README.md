# Configuration and symbols: compilation inputs

This directory contains compiler configuration and the name/type environment.
For runtime values and services, see the
[Interpreter environment](../../../Microsoft.PowerFx.Interpreter/Environment/README.md).
The central separation is **what names mean at compile time** versus **what
values occupy those names during a particular evaluation**.

## Engine configuration is not evaluation state

[PowerFxConfig](PowerFxConfig.cs) supplies features and configured symbols/functions.
[Features](Features.cs) controls language compatibility behavior.
Parser options are separate inputs: culture, numeric literal mode, and whether
side-effecting syntax is allowed must reach the right stage. A feature bundle
such as `Features.PowerFxV1` is convenient, but does not prove that independently
configurable flags can be assumed to have identical settings.

Core's built-in declarations describe compilation. A backend can restrict its
`SupportedFunctions`; simply adding a declaration does not implement a function
for every backend. Built-in named types are another distinct symbol source, used
for type syntax rather than an enumeration of every runtime primitive.

## Composition defines lookup priority

[Engine.CreateResolverInternal](../Engine.cs) composes local symbols before
the engine's combined symbols on its normal resolver path. The combined engine
view includes engine symbols, supported/configured symbols, and built-in named
types. There is also a legacy `CreateResolver` override path; inspect the actual
engine rather than assuming every host uses only the default composition.

[ReadOnlySymbolTable.Compose](ReadOnlySymbolTable.cs) keeps the supplied priority
order. In [ComposedReadOnlySymbolTable](ComposedReadOnlySymbolTable.cs), named
lookup tries children in order and returns the first match. Function lookup uses
the composed function set and its overloads; it is not equivalent to selecting
one same-named variable. Binding adds lexical row scopes above these resolver
inputs; see [Binding](../../Binding/README.md).

Composition is a view, not a deep copy or a freeze. Changes to a child can change
what the composed environment exposes. Function caches therefore track versions
and have synchronization; do not cache lookup results indefinitely just because
the reference type says `ReadOnly`.

## Slots connect compilation to runtime storage

`SymbolTable.AddVariable` returns an `ISymbolSlot`. A slot is tied to its owning
table and index; two independently built tables with the same names/types do not
make their slots interchangeable. Composed tables retain the leaf owners.

`SymbolValues` in Interpreter stores values for those slots. The compilation and
evaluation environments must agree on symbol identity. Do not repair a mismatch
by looking up the printed variable name in an unrelated dictionary at runtime.

Variable properties also specify whether setting or mutating is allowed. A
variable's type alone does not grant mutation permission. A read-only variable
can still refer to a host object whose underlying state changes; these are
different contracts.

Logical and display names are both carried through lookup. Preserve their
mapping when composing symbols or introducing a wrapper. Renaming a user-facing
field is not a reason to change its logical identity.

### Symbols are fixed for a compiled expression

A compiled expression assumes its symbols do not change. If a symbol is removed or
re-typed, the host recompiles; it does not reuse the old expression. Changing one
symbol can have a radical effect on the rest of an expression, so there is little
value in keeping it (maintainer-confirmed intent).

`RemoveVariable` therefore disposes the slot (`SlotIndex` becomes -1), and using
that slot throws `InvalidOperationException`. This is intended protection, not an
incidental failure; do not make a stale slot silently resolve to a same-named or
re-added variable. Slot indices are reused, so the runtime `SymbolValues` keeps the
original slot and a reused index reads as blank rather than the removed value.
Tests: `SymbolTableTests.Slots`, `SymbolValueTests.TestRemove`.

Not established: how long `SymbolValues` retains a removed variable's old object
until its index is overwritten or the storage is released.

## Setup and concurrency

[SymbolTable](SymbolTable.cs) supports mutation for sessionful scenarios and uses
`GuardSingleThreaded` to detect invalid concurrent access. `ReadOnlySymbolTable`
does not make the underlying mutable instance thread-safe.

Configure the environment single-threadedly, then publish it for concurrent
read-only compilation. `CheckResult` records the symbol version before checking
and verifies it has not changed during binding. Treat a version mismatch as a
host lifecycle error, not a reason to retry silently with mixed metadata.

Keep the intended [threading contract](https://github.com/microsoft/Power-Fx/discussions/1551):
do not replace guards with locks in order to support arbitrary concurrent setup.
Caches that mutate during legitimate concurrent reads are a different case and
need their own protection and invalidation design.

## Tests

[SymbolTableTests](../../../../tests/Microsoft.PowerFx.Core.Tests.Shared/SymbolTableTests.cs)
cover composition, slots, versions, deferred symbols, and function caches.
[CheckResultTests](../../../../tests/Microsoft.PowerFx.Core.Tests.Shared/CheckResultTests.cs)
cover binding lifecycle and symbol changes.
[SymbolValueTests](../../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SymbolValueTests.cs)
exercise the compile/runtime boundary. Test owner identity and shadowing, not
just whether a same-named variable eventually returns a value.
