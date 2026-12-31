# Runtime environment: values and per-evaluation services

Compilation describes symbols; evaluation supplies their values and services.
Keep this boundary explicit. See [compile-time configuration](../../Microsoft.PowerFx.Core/Public/Config/README.md)
and the [interpreter overview](../README.md).

## Values must match the compiled symbols

[ReadOnlySymbolValues](ReadOnlySymbolValues.cs) pairs runtime storage with its
`ReadOnlySymbolTable`. [SymbolValues](SymbolValues.cs) stores values by the slots
obtained from that table. Slot owner identity matters, not merely a matching name
or integer index.

`SymbolValues.Set` validates the slot and the value type, then raises `OnUpdate`.
An unset valid slot reads as a blank with the slot's declared type. Passing null
to this implementation's `Set` removes the stored value; a language blank is a
`BlankValue`, not a C# null.

The name `ReadOnlySymbolValues` is not an immutability or concurrency guarantee:
the abstraction exposes `Set`, and derived implementations can wrap mutable
records or host state. Composition must preserve the identity needed to route
each slot to its owner.

```csharp
using System.Threading;
using Microsoft.PowerFx;
using Microsoft.PowerFx.Types;

var symbols = new SymbolTable();
var x = symbols.AddVariable("x", FormulaType.Decimal);
var engine = new RecalcEngine(new PowerFxConfig(Features.PowerFxV1));
var check = engine.Check("x + 1", symbolTable: symbols);
check.ThrowOnErrors();
var evaluator = check.GetEvaluator();

var values = new SymbolValues(symbols);
values.Set(x, FormulaValue.New(10m));
var runtime = new RuntimeConfig(values);
var result = await evaluator.EvalAsync(CancellationToken.None, runtime);
```

This evaluates to Decimal 11. Recreating a second table containing another `x`
is not an equivalent runtime environment for this compiled evaluator.

## Services belong to the evaluation

[IRuntimeConfig / RuntimeConfig](RuntimeConfig.cs) combine values with an
`IServiceProvider`. Services supply evaluation concerns such as culture, time
zone, clock/random behavior, resource governance, and custom host capabilities.
Do not add per-evaluation state to a globally shared function declaration.

[ParsedExpression](../ParsedExpression.cs) layers caller-supplied services ahead
of its fallback services. [BasicServiceProvider](BasicServiceProvider.cs) looks
in its own registrations first, then its inner providers in order. Preserve this
precedence when wrapping a provider; a default must not hide a host override.

Parser culture and runtime culture serve different stages. Parsing a localized
formula is not equivalent to changing how a runtime text-to-number or formatting
operation interprets culture. Similarly, time-zone behavior should use the
provided runtime service rather than scattered calls to machine-local defaults.

The cancellation token is passed to `EvalAsync`, not retained in a reusable
runtime configuration. Each evaluation creates fresh visitor state. A reusable
configuration must not accidentally capture an expired request's lifetime.

## Cancellation and resource hooks

[Governor](Governor.cs) provides `Poll`, `CanAllocateBytes`, and
`CanAllocateString`. Its default methods do not impose hard limits. A host-derived
governor can throw to abort an evaluation; allocation checks must occur before
expensive allocations for that protection to be effective.

`EvalVisitor.CheckCancel` checks the cancellation token and polls the governor.
Preserve both operations when introducing loops or asynchronous work. Resource
hooks are cooperative checks, not a sandbox or proof that every host-backed
allocation is bounded.

## Sharing and lifetimes

The [threading contract](https://github.com/microsoft/Power-Fx/discussions/1551)
allows concurrent reuse of non-side-effecting compiled evaluators after setup.
It does not authorize concurrent mutation of symbol tables, `SymbolValues`,
`RuntimeConfig`, services, or the same mutable `FormulaValue`.

Use per-evaluation values/services where state is request-specific. Shared
immutable data and thread-safe services can be reused deliberately. A fresh
visitor cannot make shared backing objects safe, and the interpreter must not
introduce independent parallelism such as `Task.WhenAll` over rows.

## Tests

[SymbolValueTests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SymbolValueTests.cs)
cover slot storage and composition;
[RecalcEngineAsyncTests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/RecalcEngineAsyncTests.cs)
cover asynchronous integration;
[ThreadingTests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/ThreadingTests.cs)
and [SingleThreadedGovernor](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/Helpers/SingleThreadedGovernor.cs)
exercise execution constraints. Test the environment through the same composition
and service path a real host uses, not only a direct call to a function body.
