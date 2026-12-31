# Binding walkthroughs

These examples connect source, binding, IR, and evaluation. They were checked
against `RecalcEngine` with `Features.PowerFxV1` in both Decimal and Float modes.
They illustrate existing behavior, not new language rules. The authoritative
behavioral examples remain in the linked `.txt` tests.

For the conceptual model, see the [binding guide](README.md). IR dumps below use
the current diagnostic notation: `s` is text, `b` Boolean, `w` Decimal, and `n`
Float. Scope numbers and dump formatting are implementation details, not a
serialization contract. The displayed IR is simplified where indicated.

## Text conversion is not a literal type change

```powerfx
Abs("10")
```

1. The parser creates a call with a text literal argument.
2. Binding selects `AbsFunction`. `MathOneArgFunction.CheckTypes` determines the
   numeric return type and requests a conversion for the literal.
3. The literal's bound type is still `String`; its recorded coercion target is
   `Decimal` in Decimal mode or `Number` (Float) in Float mode.
4. IR makes that conversion explicit and attaches the function's blank
   preprocessing.

```text
Decimal mode: Abs:w(Coalesce:w(Decimal:w("10":s), 0:w))
Float mode:   Abs:n(Coalesce:n(Value:n("10":s), 0:n))
```

The evaluated values are respectively Decimal 10 and Float 10. The Float-mode
conversion above uses the configured `Value` function; do not infer that every
text-to-Float conversion always has that spelling in IR.

For comparison, `Abs(true)` requests a Boolean-to-numeric conversion, represented
by `BooleanToDecimal` or `BooleanToNumber`, not a text parser. See
[Abs.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/Abs.txt),
[MathFunction.cs](../Texl/Builtins/MathFunction.cs), and
[IRTranslator.MaybeInjectCoercion](../IR/IRTranslator.cs).

## Blank preprocessing belongs to the compiled call

```powerfx
Abs(Blank())
```

The bound `Blank()` call still has the blank type. The declaration's
`GetArgPreprocessor` requests a zero of the numeric result type. IR translation
introduces it:

```text
Abs:w(Coalesce:w(Blank:N(), 0:w))
```

The result is Decimal 0; Float mode uses Float 0. This explains why adding a
second blank-to-zero implementation inside C# `Abs` is the wrong abstraction
level. Other backends must receive the same preprocessing decision. The runtime
registration's `NoOpAlreadyHandledByIR` marks this boundary; not all functions
use this policy. See [function execution](../../Microsoft.PowerFx.Interpreter/Functions/README.md).

## A scope exists only where the function introduces it

```powerfx
Filter(Table({x:1},{x:2}) As row, row.x > 1)
```

1. Binding processes the table argument in the outer scope.
2. `Filter`'s scope information derives the row type from that table.
3. The predicate is bound in that row scope. `row` is a `LambdaFullRecord`
   reference with `UpCount = 0`; `row.x` selects a Decimal field in Decimal mode.
4. IR gives the call a `ScopeSymbol` and translates access to `x` using that
   symbol. The alias spelling does not require a separate runtime object.
5. The predicate is lazy, so the interpreter can evaluate it for each row.

Simplified IR:

```text
Filter, Scope 1(
    Table({x: 1}, {x: 2}),
    Lazy(GreaterThan(ScopeAccess(Scope 1, x), 1)))
```

The result is the one-row table containing `{x:2}`. Float mode changes the numeric
types/operators, not the scope relationship. The related `As`, `ThisRecord`, and
implicit-field examples are in
[FilterFunctions.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/FilterFunctions.txt).

## Nested scopes must preserve outer references

```powerfx
With({x:1} As outer, With({x:2}, outer.x + x))
```

In the inner body, `outer` is a `LambdaFullRecord` with `UpCount = 1`, while the
unqualified `x` is a `LambdaField` with `UpCount = 0`. Translating both to the
innermost field named `x` would silently change the result from 3 to 4.

Simplified IR:

```text
With, Scope 1({x: 1}, Lazy(
    With, Scope 2({x: 2}, Lazy(
        Add(ScopeAccess(Scope 1, x), ScopeAccess(Scope 2, x))))))
```

The first argument of the inner `With` is itself bound before entering the new
scope. The existing specification makes this especially clear:

```powerfx
With({x:5}, With({x:x*2}, x))
```

The `x` in `x*2` is the outer value, and the final `x` is the inner value: result
10. See [With.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/With.txt).

## Binding a branch does not execute it

```powerfx
If(false, 1/0, 2)
```

Both result branches participate in checking and result-type inference. IR marks
them lazy; evaluation selects the final branch and returns 2, not a division
error. The Decimal-mode IR is:

```text
If:w(False:b, Lazy(DivDecimals:w(1:w, 0:w)), Lazy(2:w))
```

Do not solve a binding problem by evaluating a condition to decide which branch
to check, or solve an interpreter problem by eagerly evaluating every argument.
The same boundary matters for row-scope functions, which execute one bound body
in multiple runtime contexts.

## Reproduce the public view

With references to Core and Interpreter, the following C# displays the IR and
evaluates one example. It does not require debugger control or source changes.

```csharp
using System.Threading;
using Microsoft.PowerFx;

var engine = new RecalcEngine(new PowerFxConfig(Features.PowerFxV1), numberIsFloat: false);
var check = engine.Check("Abs(\"10\")");
check.ThrowOnErrors();
var ir = check.PrintIR();
var value = await check.GetEvaluator().EvalAsync(CancellationToken.None);
```

Use the existing test assemblies to inspect internal `GetType`,
`TryGetCoercedType`, and `GetInfo` when the public view is insufficient. Verify the
binding decision as well as the final value: another backend may expose a
compiler mistake that the C# evaluation path happens to mask.
