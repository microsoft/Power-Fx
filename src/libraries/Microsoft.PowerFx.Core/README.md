# Core: compiling Fx without executing it

Core owns the language compiler and the public type/value contracts shared with
hosts. It does not evaluate formulas. The C# execution backend is in
[Interpreter](../Microsoft.PowerFx.Interpreter/README.md); other backends can
consume the compiler's decisions without using that interpreter.

The design goal is correctness through simplicity. Fix a rule at the layer that
owns it, rather than adding compensating special cases to later stages.

## Follow an expression

```text
text -> lexer/parser -> syntax tree -> binding -> IR -> backend
```

| Stage | Responsibility | Start here |
| --- | --- | --- |
| Lexing/parsing | Recognize tokens and expression structure; preserve source information and recover from incomplete input. | [Lexer](Lexer), [Parser](Parser), [Syntax](Syntax) |
| Binding | Resolve names and functions, infer types, select coercions, check semantics, and record metadata. | [Binding guide](Binding/README.md) |
| IR translation | Make binding decisions explicit in a backend-oriented representation. | [IR guide](IR/README.md) |
| Execution | Evaluate the selected operations using runtime values and services. This is outside Core. | [Interpreter guide](../Microsoft.PowerFx.Interpreter/README.md) |

[Engine](Public/Engine.cs) is the compiler entrypoint.
[CheckResult](Public/CheckResult.cs) coordinates work on one expression:

1. `SetText` and `SetBindingInfo` establish inputs before any `Apply*` work.
2. `ApplyParse` obtains a syntax tree.
3. `ApplyBindingInternal` calls `Engine.ComputeBinding`, stores the binding, and
   collects diagnostics and the successful return type.
4. `ApplyIR` requires a successful check, translates the binding, and applies
   registered IR transforms.

`Engine.Check` requests binding, errors, and dependency analysis. Work is cached
within a `CheckResult`; this does not mean that all compilation happens in one
pass or that the object is safe for concurrent mutation. Binding can continue
after parse errors to support editor scenarios; executable IR has a stricter
success boundary.

For example, `Abs("10")` parses as a call with a text literal. Binding selects the
numeric function and records a conversion for its argument; the literal's bound
type is still text. IR introduces the conversion and argument preprocessing.
The interpreter executes them. See the [verified walkthroughs](Binding/Walkthroughs.md).

## Contracts between layers

- [Types](Types/README.md) describe values; they are not the values themselves.
  `DType` is the compiler representation and `FormulaType` the public abstraction.
- [Symbol tables](Public/Config/README.md) describe names and types at compile time.
  They are distinct from the runtime storage holding values for those symbols.
- [FormulaValue](Public/Values/README.md) and its subclasses define the public
  runtime value contract, even though their definitions live in Core.
- Built-in declarations in [Texl/Builtins](Texl/Builtins) specify type and semantic
  rules, scope, laziness, and argument preprocessing. Their C# implementations
  live in [Interpreter/Functions](../Microsoft.PowerFx.Interpreter/Functions/README.md).
- Host integration supplies symbols and configuration, not arbitrary alternate
  meanings for the same language operations. Preserve the existing integration
  interfaces; do not introduce host-specific exceptions into general rules.

`Texl` is the historical internal name for Fx, not another language.

## Public veneers over internal contracts

Power Fx began inside the Power Apps monolith and was extracted into a reusable
library with a deliberately small public surface. Power Apps could not move onto
that surface in every case; it still needs the fuller internal contracts, which it
reaches through `InternalsVisibleTo` ([AssemblyProperties.cs](AssemblyProperties.cs)).
So the dual shape is intentional, not accidental duplication:
internals stay powerful, public types are narrower and easier to keep compatible.

| Public surface | Internal contract it fronts | What the veneer leaves out |
| --- | --- | --- |
| `FormulaType` | `DType` | Full internal type machinery |
| `SymbolTable` / `ReadOnlySymbolTable` | `INameResolver` | Document, entity, and control-specific resolution (for example `LookupExpandedControlType`, Power Apps only) |
| `FunctionInfo` | `TexlFunction` | Binding, type checking, and IR behavior; keeps name, arity, signatures, categories |
| `ExpressionError` | `IDocumentError` | Entity/parent context, inner errors, fix suggestions, internal exceptions; built by projection, not by holding a reference |

Consequences when changing code:

- "Internal" does not mean free to change or remove. Power Apps and other hosts may
  depend on it; public API compatibility alone does not prove they are unaffected.
- Do not expose an internal type publicly to save a conversion. Extend the veneer
  deliberately, keeping it small.
- Do not collapse a public/internal pair into one type as a cleanup.
- The pairs differ in kind: `FormulaType` wraps its internal object, while
  `ExpressionError` is a projection copied from `IDocumentError`. Check which before
  assuming a public object stays in sync with its internal counterpart.

Evidence: the history was supplied by a maintainer; code evidence is the types
above and [#503](https://github.com/microsoft/Power-Fx/pull/503), which describes
`SymbolTable` as following the `FormulaType`/`DType` pattern. Which internal
contracts Power Apps still requires is not discoverable from this repository.

## Behavioral authority and safe changes

The shared [expression `.txt` tests](../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/README.md)
are the executable behavioral specification, intended for multiple implementations
including C#, JavaScript, and SQL. Prefer them for host-independent language
coverage; use C# tests for compiler structures, public APIs, and infrastructure.
The [language documentation](../../../docs/README.md) gives additional context.

An implementation/test disagreement requires human resolution, not an automatic
expected-result update. For a genuine coverage gap, existing Power Apps behavior
is the authority: propose a minimal formula, expected behavior, and rationale for
human confirmation. This standalone repository cannot itself establish what an
upstream host does.

Language-semantic changes affect customer formulas and are more serious than C#
API breaks, which hosts can absorb through a coordinated NuGet upgrade. Do not
start a new language feature without approval from Mike Stall (@MikeStall) or
Greg Lindhorst (@gregli-msft).
Keep fixes focused and separate independent discoveries into separate PRs.

## Shared state and threading

[Mike's threading notes](https://github.com/microsoft/Power-Fx/discussions/1551)
define the intended contract: setup/mutation is single-threaded; read-only
compilation and non-side-effecting evaluations can be shared across threads.
Favor immutable shared state. Read-only views are not snapshots of mutable
objects; caches still need synchronization and a lifetime strategy. See the
[configuration guide](Public/Config/README.md) and
[runtime environment guide](../Microsoft.PowerFx.Interpreter/Environment/README.md).

## Finding evidence for a change

Start with the `.txt` case for the operation, then follow its declaration and
binding into IR. Useful structural tests include
[BindingEngineTests](../../tests/Microsoft.PowerFx.Core.Tests.Shared/BindingEngineTests.cs),
[CheckResultTests](../../tests/Microsoft.PowerFx.Core.Tests.Shared/CheckResultTests.cs),
and [IRTranslatorTests](../../tests/Microsoft.PowerFx.Core.Tests.Shared/IRTests/IRTranslatorTests.cs).
The linked subsystem guides identify more specific tests. Do not treat successful
C# evaluation alone as proof that binding and code generation are correct for
other backends.
