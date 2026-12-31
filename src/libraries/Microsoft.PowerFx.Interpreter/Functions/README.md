# Functions: execute the declared contract

The [Core declarations](../../Microsoft.PowerFx.Core/Texl/Builtins) specify which
calls are valid, their return types, coercions, scopes, laziness, and argument
preprocessing. This directory implements their C# runtime behavior. Read the
declaration, IR translation, registration, and implementation together before
changing a function.

See [Core's behavioral change rules](../../Microsoft.PowerFx.Core/README.md#behavioral-authority-and-safe-changes)
before introducing new semantics. New language features require approval before
implementation or feature-defining tests begin.

## Registration is more than a name-to-delegate map

[Library](Library.cs) is a partial class split across `Library*.cs` files.
`FunctionImplementations` is keyed by the bound `TexlFunction`, not just the
function's spelling. Scalar/table and typed/untyped overloads can have different
contracts and implementations.

The library combines scalar and table registrations. Core registration alone
does not make a declaration executable here, and a C# implementation alone does
not expose it through binding. `RecalcEngine` advertises the backend's supported
function set from this library.

Some functions use `StandardErrorHandling`; others have custom invokers because
evaluation order, laziness, or mutation needs special treatment. Do not apply a
scalar eager wrapper to a short-circuiting or row-scope function.

## Inspect the wrapper before changing the body

[StandardErrorHandling](StandardErrorHandling.cs) builds a configurable pipeline:

1. Check incoming finite numeric arguments.
2. Expand omitted arguments.
3. Apply the registered blank replacement policy.
4. Perform runtime type and value checks.
5. Combine argument errors.
6. Apply a configured early return, such as blank, empty string, or false.
7. Invoke the target implementation and check the numeric result.

This is the wrapper's sequence, not a claim that every function uses every policy
or shares one blank/error rule. Inspect the particular registration's policies.
Runtime checking still matters for host values and cases where static types do
not establish a usable runtime value.

In particular, `NoOpAlreadyHandledByIR` means the compiler has already introduced
the preprocessing for that call. Adding it again to the scalar implementation
can create inconsistent behavior between direct scalar calls, table wrappers,
and other backends.

## Example: Abs

The chain is:

```text
Core AbsFunction / MathOneArgFunction
  -> type checking and numeric coercion
  -> IR argument preprocessing
  -> Library registration / StandardErrorHandling
  -> LibraryMath.Abs -> Float or Decimal implementation
```

`Abs` supports native Decimal. Its declaration requests a result-typed zero for
blank arguments; IR introduces `Coalesce(argument, zero)`. The runtime wrapper
uses `NumberOrDecimal` and leaves that blank preprocessing to IR. Do not change
`AbsDecimal` to round-trip through `double`, or implement text parsing there
because `Abs("10")` succeeds: the conversion was already compiled.

See [MathFunction](../../Microsoft.PowerFx.Core/Texl/Builtins/MathFunction.cs),
[LibraryMath](LibraryMath.cs), and the
[walkthroughs](../../Microsoft.PowerFx.Core/Binding/Walkthroughs.md).

## Lazy arguments and row scope

`EvalVisitor` supplies lazy arguments as `LambdaFormulaValue` objects. Logical
functions in [LibraryLogical](LibraryLogical.cs) and `If` in [Library](Library.cs)
request evaluation only as needed. For example, `If(false, 1/0, 2)` must not execute
the division. Eagerly enumerating/evaluating all arguments before dispatch would
break this contract even if the target body itself short-circuits.

`With` and table functions evaluate a lazy body with a derived `SymbolContext`.
The body is bound once but may execute in different row contexts. Preserve the
scope symbol chosen by compilation; do not resolve aliases by text again. See
[LibraryTable](LibraryTable.cs) for table implementations and the
[binding guide](../../Microsoft.PowerFx.Core/Binding/README.md) for scope creation.

Table overloads are not necessarily `foreach + scalar` equivalents. Their wrappers
handle row errors/blanks, schemas, single-column names, and argument expansion.
When changing a scalar policy, check the corresponding table registration rather
than assuming it inherits the change automatically.

## Error, resource, and test contracts

Return the appropriate language error value for a language error. Do not swallow
host exceptions or turn cancellation into blank. Poll cancellation/governor in
loops and retain allocation checks before potentially large results. Async does
not authorize new parallel evaluation of rows or arguments.

For host-independent behavior, use the shared
[`.txt` specification](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/README.md).
Start with the existing function file, for example
[Abs.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/Abs.txt).
Choose focused cases covering the changed behavior: relevant blank/error inputs,
coercions, numeric modes, scalar/table shapes, and lazy branches. Do not rewrite
established expected results to match an implementation change.

The interpreter's
[FileExpressionEvaluationTests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/FileExpressionEvaluationTests.cs)
shows the existing configuration matrix. Its bundled settings are not proof
that every independently configurable feature interaction is covered.
