# Binding: assign meaning to syntax

[Binder.cs](Binder.cs) contains both `TexlBinding`, the results of binding one
syntax tree, and its private `Visitor`, which computes those results. Read this
as a compiler analysis, not an evaluator. The binder must serve editors and
multiple execution backends, not just the C# interpreter.

Start with the [Core pipeline](../README.md) and the
[concrete walkthroughs](Walkthroughs.md) before following an individual visitor.

## The result is a tree plus side tables

The binder does not replace the syntax tree with a second, typed tree. It keeps
`Top` and stores information indexed by `TexlNode.Id`:

| Information | Main storage/accessors | Why it is separate |
| --- | --- | --- |
| Bound type | `_typeMap`, `GetType`, `SetType` | Describes what the expression produces before an enclosing conversion. |
| Requested conversion | `_coerceMap`, `TryGetCoercedType`, `SetCoercedType` | A parent may require a different type without changing the child's original type. |
| Resolved meaning | `_infoMap`, overloaded `GetInfo` | Distinguishes fields, scope records, globals, selected function overloads, and other kinds of references. |
| Scope dependencies | `_lambdaScopingMap`, `ScopeUseSet` | Records which enclosing scopes a node depends on. |
| Execution/host metadata | Async state, purity/side-effect flags, delegation/pageability, query options | Backends and hosts need more than the expression's result type. |

For `Abs("10")`, `GetType` on the text literal remains `String`. Its coercion
target is numeric. Replacing the literal's type with its target would lose the
information IR translation needs to introduce the conversion.

These maps belong to this binding of this tree. Do not reuse node IDs or metadata
from an unrelated parse, or put per-expression analysis on a shared symbol/type.

## Entry and traversal

`Engine.ComputeBinding` obtains the parse, composes the resolver, creates
[BindingConfig](BindingConfig.cs), and calls `TexlBinding.Run`. `Run` allocates a
binding and visits `Top`. A follow-up `VoidToErrorTexlVisitor` handles the
non-side-effecting context. See [Engine](../Public/Engine.cs) for the actual inputs.

The visitor is not a uniform bottom-up walk:

- Literals assign a type directly.
- `Visit(FirstNameNode)` resolves identifiers in the current lexical context.
- `PostVisit(DottedNameNode)` interprets member access using the left-hand type
  and binding information.
- Unary/binary operator visitors call the shared checking routines and commit
  both result types and required operand conversions.
- `PreVisit(CallNode)` often visits children itself and returns `false` to stop
  automatic traversal. Functions can determine the meaning and scope of their
  arguments, so visiting every child first would be wrong.

When changing traversal, account for already-visited arguments, scope restoration,
and `FinalizeCall`. Duplicate visitation is not necessarily harmless: setters
assert invariants, and earlier arguments may establish context for later ones.

## Names and scopes

There are two distinct forms of scoping:

1. The host-provided resolver and composed [symbol tables](../Public/Config/README.md)
   supply globals, parameters, functions, types, and other host symbols.
2. The visitor's linked `Scope` chain represents lexical scopes introduced by
   calls such as `With`, `Filter`, and `Sum`.

The ordinary field lookup path searches row scopes from inner to outer before
falling back to external resolution. Explicit global disambiguation (`[@name]`),
row aliases, column identifiers, and host-local scope resolution have distinct
paths; do not collapse them into a single string lookup. Logical/display-name
mapping is part of resolution, not merely a display operation.

[FirstNameInfo](BindInfo/FirstNameInfo.cs) records the definition and use nesting
levels. `UpCount = NestSrc - NestDst` identifies how far outward a row-scope
reference reaches. `LambdaField` means a field in a scope; `LambdaFullRecord`
means the scope record itself, for example an alias or `ThisRecord`.
[ScopeUseSet](ScopeUseSet.cs) propagates the corresponding dependencies through
larger expressions.

`FunctionScopeInfo` describes how a function creates a scope and which arguments
use it. In `Filter(table, predicate)`, the table is bound in the outer context;
its row type then supplies the predicate's scope. An `As` alias identifies that
scope; it does not create another runtime record or variable slot.

Not every scope is a row scope. `Scope.CreatesRowScope` distinguishes temporary
contexts used for such tasks as inline-record name mapping. Avoid equating scope
chain length with lambda nesting in new code.

## Function calls: context before overload selection

The declarations in [Texl/Builtins](../Texl/Builtins) and
[TexlFunction](../Functions/TexlFunction.cs) participate in binding. Function
behavior should not be inferred from its name or hardcoded again in a backend.

`PreVisit(CallNode)` separates several cases:

- Unknown functions still visit arguments and record diagnostics, so analysis can
  continue on incomplete or invalid formulas.
- Metadata/type arguments and column-name identifiers are not ordinary value
  expressions. Follow their dedicated paths before changing their traversal.
- Scope-bearing functions must establish input types before binding scoped
  arguments. The current implementation restricts multiple scope-bearing
  overloads and has special handling for an untyped-object alternative; these
  are implementation constraints, not a general language overloading design.
- Ordinary bottom-up calls bind arguments and then resolve applicable overloads.

For ordinary overload selection, [BinderUtils.TryGetBestOverload](BinderUtils.cs)
filters by arity, tries type checking, prefers a match without coercion, and
otherwise retains the match requiring fewer argument coercions. Encounter order
can therefore matter for ties. User-defined functions have explicit shadowing
handling; do not replace this logic with a generic C#-style overload algorithm.

Function checks return a result type and a node-to-coercion map. Successful
choices are committed to the binding. Failed candidates must not leave their
coercions attached to the tree. If no overload succeeds, the binder chooses a
candidate for useful diagnostics rather than treating that candidate as valid.

Read `HandleCheckInvocation`, `CheckTypes`, and `CheckSemantics` together when
changing a function rule. Operator checks also live in
[BinderUtils](BinderUtils.cs); a fix to a general operation should not be hidden
in one function implementation.

## Metadata is part of correctness

`FinalizeCall` and the node-specific visitors propagate purity, side effects,
scope use, delegation information, and related properties. A formula can have
the right result type and still be incorrectly compiled if this information is
wrong.

Async state distinguishes the node's computation from a conversion attached to
it. `IsAsync`, `IsAsyncWithoutCoercion`, and `IsAsyncCoercion` are not synonyms:
node async state propagates up the tree, while coercion state is tracked on the
coerced node. Preserve that distinction rather than marking every related type
or data-source-backed value async.

Likewise, mutation and volatile-variable analysis prevent a backend from lifting
or caching an expression whose value can change during a statement chain. Do not
remove this metadata because the C# interpreter happens to evaluate an example
correctly without an optimization.

## Errors and partial information

Binding intentionally runs on some trees with parse errors for IntelliSense.
An error type or a `CallInfo` on a failed call is recovery information, not proof
that the expression is executable. Avoid assuming that a call has full arity or
all identifiers resolve just because its node exists.

`Deferred` supports partial type information during checking. The deferred-type
handling in `BinderUtils` can suppress type errors that cannot yet be decided.
IR translation rejects unresolved deferred values; do not turn this editor
capability into a new runtime type by accident.

Keep diagnostics at the layer that knows the error. Resource text is in
`src\strings\PowerFxResources.en-US.resx`; update the English resource only.
A separate localization process owns the other languages.

## Investigating and testing a change

1. Find the existing `.txt` behavior and its feature/parser setup.
2. Identify the first incorrect result: syntax, lookup, type, coercion, metadata,
   IR, or evaluation. Fix that layer rather than adding downstream compensation.
3. Inspect `GetType` and `TryGetCoercedType` separately. For names, inspect
   `GetInfo`, `Kind`, and `UpCount`; for calls, inspect the selected function.
4. Inspect the translated IR and run the formula in the relevant configurations.
   Independently configurable flags must not be assumed to move together.
5. Add host-independent coverage to the shared `.txt` specification. Add C# tests
   when the contract being checked is a compiler structure or integration API.

The public `CheckResult.GetNodeType`, `GetFunctionInfo`, and `PrintIR` provide
diagnostics without implementing another binder. Internal binding access is also
available to the existing test assemblies. Instrument only the question under
investigation; do not retain diagnostic mutations in production code.

Useful starting points:

- [BindingEngineTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/BindingEngineTests.cs): binding failures, lazy types, and scoped/identifier arguments.
- [CheckResultTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/CheckResultTests.cs): staged checking and symbol changes.
- [IRTranslatorTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/IRTests/IRTranslatorTests.cs): scope/lazy-argument translation.
- [With.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/With.txt), [FilterFunctions.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/FilterFunctions.txt), and [Abs.txt](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/Abs.txt): portable behavioral examples.

From the repository root, an example focused structural test run is:

```powershell
dotnet test .\src\tests\.Net7.0\Microsoft.PowerFx.Core.Tests\Microsoft.PowerFx.Core.Tests.csproj --no-restore --filter "FullyQualifiedName~BindingEngineTests|FullyQualifiedName~CheckResultTests|FullyQualifiedName~IRTranslatorTests"
```

This is an investigation recipe, not a complete PR validation policy. If current
code and the behavioral specification disagree, stop and request human resolution.
