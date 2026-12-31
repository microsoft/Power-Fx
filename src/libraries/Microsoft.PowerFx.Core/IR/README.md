# IR: explicit compiler decisions for backends

The intermediate representation makes the compiler's semantic decisions explicit
so that each backend does not need its own name resolver, overload selection, or
coercion matrix. It is not a second parser or a promise that every backend
supports every operation.

This was a deliberate choice over letting backends consume the bound syntax tree:
the IR separates syntactic semantics (what the text means) from execution
semantics (what it does). That makes a new backend easy to write and keeps multiple
backends behaving the same, because they share one set of decisions instead of each
re-deriving them (maintainer-confirmed rationale).

[IRTranslator](IRTranslator.cs) consumes a successful
[binding](../Binding/README.md), not syntax alone. `CheckResult.ApplyIR` translates
the binding and then runs configured IR transforms. `CheckResult.PrintIR()`
prints a diagnostic representation. Its text is asserted in some tests (for example
`IRPrintTest`) and the pretty printer aims for a stable, compact, deterministic
format, but it is not a persistence or interchange format.

## What is normalized

| Source or binding construct | IR representation |
| --- | --- |
| Overloaded operators | Typed operation kinds, selected using bound operand/result types. |
| `And` / `Or` operator syntax | Function calls with lazy operands where required. |
| Power / concatenation operator syntax | Calls to the corresponding functions. |
| Bound name | A scope access or resolved object, rather than a new string lookup. |
| `As` alias | The translated left expression; the alias has already done its binding job. |
| Requested coercion | Explicit conversion nodes or calls, including aggregate conversions. |
| Lazy function argument | `LazyEvalNode`, evaluated by the backend only when requested. |

Syntax and IR both have types named `CallNode`, `BinaryOpNode`, and others.
Check the namespace: `Microsoft.PowerFx.Syntax` nodes are not
`Microsoft.PowerFx.Core.IR.Nodes` nodes.

## Function translation is driven by the declaration

The call visitor uses the `CallInfo.Function` selected by binding; it does not
resolve overloads again. It translates arguments using the declaration's scope,
laziness, identifier-parameter, and preprocessing metadata.

For example, a column identifier can become a logical-name string literal rather
than an evaluated variable reference. Lazy arguments are wrapped and translated
in a row scope only when `ScopeInfo.AppliesToArgument` says that scope applies.
Laziness and row scope are separate properties: `If` has lazy branches but does
not introduce the same row context as `Filter`.

`AttachArgPreprocessor` applies declaration-driven argument handling, such as
blank-to-zero/empty-string replacement or truncation. A function can also
override `CreateIRCallNode` to rewrite the call. Inspect these mechanisms before
adding another function-specific rule to a backend.

## Coercions are explicit, but not all unary

`MaybeInjectCoercion` compares the original bound type with the separately
recorded target and asks [CoercionMatrix](CoercionMatrix.cs) for the conversion.
Depending on the types, translation can emit:

- A typed `UnaryOpNode`, such as Boolean-to-number.
- A call such as `Decimal`, `Value`, or `Float` for text conversion.
- An `AggregateCoercionNode` for record/table field conversions.

Do not add an interpreter-only implicit conversion when the language conversion
should be explicit for all backends. Also do not wrap an already-coerced operand
again because its source syntax still looks nonnumeric. For numeric/date
operators, follow [BinaryOpMatrix](BinaryOpMatrix.cs) and the translator together.

`Abs(Blank())` illustrates a different mechanism: its blank default is introduced
by argument preprocessing as `Coalesce(Blank(), typed zero)`. The blank node does
not simply become a numeric literal during binding. See the
[walkthroughs](../Binding/Walkthroughs.md).

## Scope identity survives; alias spelling does not

A scope-bearing call has a `ScopeSymbol`. A `ScopeAccessNode` refers to that
symbol, with a `ScopeAccessSymbol` identifying a field when needed. This is how
an inner expression can refer to an outer row even when both rows have a field
named `x`. Re-resolving names at runtime would discard that distinction.

`ResolvedObjectNode` similarly carries a bound object, for example a global's
symbol information. Its payload is not necessarily a literal runtime value;
the interpreter can use it to retrieve a value from a symbol slot.

## Preserve context when rewriting

[IRContext](IRContext.cs) carries result type, source span, and mutation context.
Compiler-generated nodes may have no source span. Preserve the relevant context
when replacing nodes; it affects diagnostics and copy-on-write handling, not
just pretty-printing.

An IR transform must preserve laziness, scope references, conversions, and error
behavior, not only produce the same result for a pure literal expression.
Unresolved `Deferred` types are deliberately not executable through translation.

## Node result types are relied on

Power Fx expressions are strongly typed with no polymorphism: every expression has
a known type at compile time (maintainer statement). The IR carries that type on
each node as `IRContext.ResultType`, and consumers rely on it:

- Coercion nodes are created with the target type as their `ResultType`, so an
  explicit coercion is what makes a node produce the type its parent expects.
- The interpreter selects behavior from it, for example Decimal versus Float
  aggregators and operators, typed blank and error values, table schemas, and
  option-set results.
- `EvalVisitor` checks that some function results match the node's `ResultType`
  and throws `RuntimeMisMatch` otherwise; errors and blanks are exempt. The check
  currently applies only to functions through one adapter, and
  [#2820](https://github.com/microsoft/Power-Fx/issues/2820) records the intent to
  apply it to all implementations.

A transform or optimizer that replaces a node must keep its `ResultType` accurate
(inference from the code above, not a stated maintainer rule). Preserve the other
`IRContext` information too, as described above.

Record and table coercion is not exact: when no individual field needs coercion,
`GetAggregateCoercionNode` returns the child unchanged. A node's `ResultType` is
then its own static type, which the parent accepts but which may have a wider
schema than the parent's declared type.

Record and table values may therefore carry more fields at runtime than a node's
static `ResultType` declares. The static type is authoritative, and runtimes are
limited by it. Coercion does not narrow values at runtime, to avoid a significant
performance cost (maintainer-stated). A backend must not assume a value's field
set equals the static type's (inference, approved as written by the maintainer).

## The IR is internal for now, intended to be public

The intent is for the IR tree to become a public API that supports many backend
compilers, not just today's. For example, an optimization engine could take a set
of Power Fx constraints, run them through an optimizer, and return an optimization
result. It has not been made public yet; doing so creates a versioning commitment
the maintainers were not ready for, so keeping it `internal` limits that
commitment. Only a few components read the IR, and all existing external consumers
are internal to Microsoft.

Internal does not mean free to change:

- A host that cannot walk the IR, for example because it meets an unfamiliar new
  node, fails execution. An optional transformation may skip itself instead. That
  is acceptable for an optimization, for delegation (which has fallback behavior),
  or for anything not strictly necessary.
- Interpreter-only tests will not show that a new node or a changed shape breaks
  such a host. Outside contributors cannot run the external consumers' tests, so
  get a maintainer's agreement before changing the translation of an existing
  construct or adding a node type.
- Check the in-repo readers: `EvalVisitor`, `ODataVisitor` (Connectors),
  `DependencyVisitor`, and any `IRTransform`. `ApplyDependencyInfoScan` deliberately
  reads the original, pre-transform tree (`IRResult.TopOriginalNode`) so that host
  transforms do not complicate dependency analysis.
- Design nodes and their metadata for any backend, not for one existing consumer.

The same split between a narrow public surface and richer internals is described
in the [Core README](../README.md#public-veneers-over-internal-contracts).

## Known inconsistencies

Observed while reviewing the code against this guide. None is a confirmed
maintainer-decided defect; check status before relying on or "fixing" them.

- **Confirmed (legacy mode only):** with `Features.None`, `Table({a:1},{a:2}).a`
  translates to `SingleColumnTableAccessNode`. `EvalVisitor` returns a
  `NotSupported` error value, while `DependencyVisitor` and `RewritingIRVisitor`
  throw `NotImplementedException`. V1 mode rejects the syntax at bind time.
- **Suspected, not reproduced:** `DependencyVisitor.Visit(AggregateCoercionNode)`
  visits `FieldCoercions` but not `Child`, unlike `RewritingIRVisitor`. This could
  omit dependencies of the coerced expression. `ApplyDependencyInfoScan` is
  marked `[Obsolete("Preview")]` and is the only user of `DependencyVisitor`
  (`ApplyDependencyAnalysis` is a separate syntax-based finder). It was added in
  #2827 (issue #2809) with no discussion of `Child`. A Dataverse-side issue,
  [Power-Fx-Dataverse#506](https://github.com/microsoft/Power-Fx-Dataverse/issues/506),
  says the Dataverse Plugins product uses this scan to find the tables an expression
  reads or writes so users can be blocked from deleting them, and asks that the
  implementation be validated as robust. Whether that product still calls the Core
  scan is not established.
- **Cosmetic:** the `LazyEvalNode` that `And`/`Or` wrap around their right operand
  uses the whole expression's `IRContext`, whereas function-argument lazies use
  the argument's own. `AggregateCoercionNode.ToString` omits `Child`.
- **Intent unresolved:** with `Features.None`, a comparison of incompatible types
  such as `1 = "a"` or `1/0 = "a"` translates to the constant `False` (`True` for
  `<>`), and both operands are dropped, so their errors never occur. The V1 binder
  reports these as errors. The branch came from #479 with no rationale found. The
  maintainer stated the general principle that IR should not be generated when the
  binder reports errors, but legacy mode reports no error here, so that principle
  does not settle this path. The translator also still contains handling for
  errored bindings (`ErrorNode`), which `ApplyIR` normally prevents by calling
  `ThrowOnErrors` first.

## Tests and examples

[Core IRTranslatorTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/IRTests/IRTranslatorTests.cs)
assert lazy wrapping, types, and source spans.
[Interpreter IR tests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/IRTests/IRTests.cs)
exercise coercion and scope behavior, and
[RewritingIRVisitorTests](../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/IRTests/RewritingIRVisitorTests.cs)
cover transformations. Use structural tests for the IR contract and shared
`.txt` tests for observable language behavior; neither replaces the other.

