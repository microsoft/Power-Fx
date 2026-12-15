# Types: preserve meaning, not just shape

[DType](DType.cs) is the internal type representation used by binding, function
checks, and IR translation. [FormulaType](../Public/Types/FormulaType.cs) is the
public abstraction around it. A type is not a
[FormulaValue](../Public/Values/README.md).

## Internal and public representations

`DKind` distinguishes primitives, aggregates, and compiler-only states. `DType`
adds record/table fields and metadata, including display names, data-source
associations, and option-set information. Two values that look similar in a
debugger's field listing need not be interchangeable compiler types.

`FormulaType.Build` maps internal types to the public hierarchy. Not every
internal state is an ordinary public value type. Prefer the existing conversion
and construction helpers to casts or a second mapping from `DKind`.

`DType` is marked `ThreadSafeImmutable`. Operations commonly return new types;
do not mutate a shared instance to attach per-binding information. When changing
type-building code, preserve the metadata the operation is supposed to carry,
not just its visible field names.

## Numeric terminology is easy to misread

| Name in C# | Meaning |
| --- | --- |
| `DType.Number`, `DKind.Number`, `FormulaType.Number` | Floating point, represented by `double` / `NumberValue`. |
| `DType.Decimal`, `FormulaType.Decimal` | Decimal arithmetic / `DecimalValue`. |
| Formula-language named type `Number` | A configurable alias in the engine's named-type symbols. |

Three settings have different jobs: the named-type alias, parser
`NumberIsFloat` for literals, and binding `NumberIsFloat` for applicable
conversions and numeric defaults. Engine convenience APIs coordinate these
settings; direct compiler APIs still need deliberate configuration. The
[RecalcEngine constructor](../../Microsoft.PowerFx.Interpreter/RecalcEngine.cs)
documents the distinction.

Do not silently funnel Decimal through `double`, or assume that a helper named
"number" supports both representations. Functions state their numeric behavior
through type checking and IR preprocessing; see
[MathFunction](../Texl/Builtins/MathFunction.cs) and the
[numeric walkthrough](../Binding/Walkthroughs.md).

## Different type questions have different answers

Before changing a call site, identify which question it is asking:

| Operation | Question |
| --- | --- |
| Equality | Are these types equal under the type representation's equality rules? |
| `destination.Accepts(source, ...)` | Can this destination accept that source under the supplied compatibility/exactness rules? |
| `source.CoercesTo(destination, ...)` | Is an allowed conversion available, and what does that conversion require? |
| `Supertype` / `Union` | What common or combined type should the operation produce? |
| `ToRecord` / `ToTable` | What is the corresponding row or table type? |

Read the relevant overload and its flags. These operations are not synonyms for
"the fields look alike." Acceptance is directional; accepting a value also does
not mean that arbitrary runtime conversion code can be skipped.

Binding records conversions separately from original node types. The
[CoercionMatrix](../IR/CoercionMatrix.cs) chooses the explicit IR operation for a
conversion; it is not a replacement for deciding whether the language permits
that conversion in the first place.

## Blank, error, and incomplete information

- `ObjNull` is the internal blank kind. Runtime blanks can also carry a declared
  expected type, for example a missing field in a unioned record type.
- `Error` in compiler type analysis and an `ErrorValue` produced by evaluation
  are different concepts. Do not treat a recoverable binding diagnostic as a
  normal executable expression.
- `Invalid`, `Unknown`, and `Deferred` are analysis states, not alternate spellings
  of blank. Some identifier-only argument positions intentionally have no value
  type. Deferred checking supports incomplete information, not runtime evaluation
  of an unresolved type.
- `Void` has context-dependent restrictions, including side-effecting versus
  value-producing contexts. Reuse the existing binder checks rather than inventing
  a blank conversion.

For records and tables, the compile-time schema can include a field absent in a
particular runtime row. [RecordValue](../Public/Values/README.md) supplies a typed
blank for that field. Do not "repair" the schema by inspecting one current row.
Lazy/custom record types also mean that eagerly enumerating and rebuilding all
fields is not always an equivalent implementation.

## Evidence and regression coverage

[DTypeTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/TypeSystemTests/DTypeTests.cs),
[TypeTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/TypeSystemTests/TypeTests.cs),
and [LazyTypeTests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/TypeSystemTests/LazyTypeTests.cs)
cover the internal/public type operations. Portable formula-level changes belong
in the shared [expression tests](../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/README.md).
Cover the relevant numeric modes, record/table shapes, blank/error cases, and
independent feature settings rather than only the default happy path.
