# Values: the host/interpreter boundary

[FormulaValue](FormulaValue.cs) is the runtime representation of an Fx value.
These public contracts live in Core so hosts and backends can exchange values
without depending on the C# interpreter. A value carries a
[FormulaType](../../Types/README.md); the type alone does not contain its data.

## Preserve the distinction between values, blanks, and errors

`NumberValue` wraps Float/double, while `DecimalValue` wraps Decimal. Avoid lossy
round-trips through `double` when the declared type is Decimal. Language blanks
and errors are objects (`BlankValue`, `ErrorValue`), not C# null or arbitrary host
exceptions.

[DValue<T>](DValue.cs) represents one of a valid value, blank, or error. In
particular, `TableValue.Rows` is `IEnumerable<DValue<RecordValue>>`: a table row
need not contain a valid record. Handle all three states before accessing a row's
fields. A blank row, an error row, and a record whose fields are blank are not
interchangeable.

## Record schemas and host field access

[RecordValue](RecordValue.cs) supports host-backed records. The declared
`RecordType` determines the fields visible to compiled code. Its field-access
path validates the host implementation's result:

- Returning "found" requires a non-null value.
- Returning "not found" requires null; the public access path produces a blank
  of the expected field type.
- A returned scalar must agree with the expected type, except that blanks are
  retagged to the expected type and error values remain errors.
- Aggregate values can be projected through compile-time type wrappers.

A violation is a host contract failure, not a new Fx error rule. Do not catch it
and silently replace it with blank.

Maintainer-stated: `Type` is the semantically correct view of what a value
exposes. If an implementation holds fields that are not in `Type`, they must be
completely hidden and not discoverable. The code agrees: `Fields` enumerates
`Type.FieldNames`, and `GetField` looks fields up through `Type`. Do not add a
path that reveals extra fields.

The distinction between the static schema and fields actually present matters.
For example:

```powerfx
First(Table({a:5}, {b:10})).b
```

The unioned row schema includes `b`, but the first row does not contain it.
Access returns a typed blank. This does not mean the parser/binder accepts any
undeclared field on any record. It also does not justify materializing all
missing fields when passing a partial record to a mutation operation: original
field enumeration is distinct from enumerating the unioned schema.

## Tables are not necessarily in-memory lists

[TableValue](TableValue.cs) exposes rows through an enumerable. A host can supply
custom storage, indexing, counting, mutation, or delegated behavior. Do not assume
that `Count()` is cheap, enumeration is a snapshot, or materializing all rows is
semantically or operationally free.

`Index` is **1-based** and returns a `DValue<RecordValue>`, including an error for
out-of-range access. By default `Count()` and `Index` work over `Rows`, so an
error or blank row counts as a row and is returned at its position (observed in
`TableValue.cs`; a host override may differ). `TableValue.ValueName` is the common `Value` column convention
for scalar tables, not a guarantee about every table's schema.

When adapting host-backed tables, preserve row types, blank/error rows, and the
intended mutation behavior rather than rebuilding from `ToObject()` output.

## Immutability and copy-on-write

Do not assume all `FormulaValue` instances are immutable because their type
objects are. Host records/tables and mutable implementations can carry shared
state. `CanShallowCopy` / `MaybeShallowCopy` support mutation handling; not every
value supports copying.

IR carries mutation context so the backend can apply the appropriate copy
behavior. Observed in the code, not stated by a maintainer: copying is lazy and
happens at the mutation. When the interpreter evaluates a variable in a mutation
position, `EvalVisitor.GetVariableOrFail` calls `MaybeShallowCopy()` and stores
the copy back into the variable's slot. Records copy into an `InMemoryRecordValue`
(a finite set of fields). The built-in in-memory tables copy their row list,
and nested values are copied as the mutation traverses them. The `RecordValue` copy
comment says a table's rows may be unbounded and so can't be assumed copyable. The base
`CanShallowCopy` is `false`, so `MaybeShallowCopy()` returns the same instance for a custom
`TableValue` that doesn't override it (inference: a mutation then acts on the original
object). `RecalcEngine.UpdateVariable` rejects a
`TableValue` whose `CanShallowCopy` is false, so a host-backed table must
support copying to be stored through that API.

Changing a wrapper or introducing caching must not accidentally share
mutable state across evaluations. See the
[threading contract](https://github.com/microsoft/Power-Fx/discussions/1551) and
[runtime environment guide](../../../Microsoft.PowerFx.Interpreter/Environment/README.md).

## Host conversion and expression serialization

`ToObject()` converts to a .NET representation for host use. It is not expression
serialization. The `AsBoolean`, `AsDouble`, and `AsDecimal` convenience APIs are
documented on [FormulaValue](FormulaValue.cs); their host-facing defaults do not
define blank handling for every language operation. Use typed value APIs for
semantics, not comparisons of debugger strings or an assumed JSON shape.

### Persistence preserves types as well as data

`ToExpression()` is intended to facilitate storing and restoring supported
values. Its default representation targets equivalent type and value when
evaluated in the invariant locale, not reproduction of the original formula,
aliases, culture, or lexical spelling. The
[original review](https://github.com/microsoft/Power-Fx/pull/690#discussion_r984811819)
states that contract explicitly.

This intended contract is not a claim that every current serializer is lossless.
For example, [DateTimeValue](DateTimeValue.cs) emits milliseconds but omits
sub-millisecond ticks. The existing
[serialization tests](../../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SerializationTests.cs)
remove that precision before comparing values and reference
[issue #849](https://github.com/microsoft/Power-Fx/issues/849). Treat this as a
current implementation limitation, not permission to weaken the intended
round-trip contract or silently change expected behavior.

Type preservation matters even when there is no visible data. An empty table
still has a schema, and a typed blank is not the same type as `Blank()`. The
serializer can encode an empty table with a Decimal column `x` as:

```powerfx
FirstN(Table({x:Decimal("0")}),0)
```

The row is removed during evaluation but establishes the table's column type.
Records containing typed blanks or empty tables need the same preservation
recursively. Empty-table serialization was explicitly identified as important
for Cards in the
[aggregate serializer review](https://github.com/microsoft/Power-Fx/pull/690#discussion_r979137732).

`UseCompactRepresentation` is a different, human-friendly mode, not a persistence
shortcut. It can emit `Table()` for that empty table or `Blank()` for a typed
blank, losing type information. The
[compact-mode review](https://github.com/microsoft/Power-Fx/pull/782#discussion_r1002595740)
explicitly permits weaker reconstruction fidelity. See the warning on
[FormulaValueSerializerSettings](../Config/FormulaValueSerializerSettings.cs).

### Host-backed values need more than a generic field dump

An expression is not an environment bundle. Referenced functions and symbols
must be available when restoring it; an option-set expression, for example,
refers to its named option set. Support also depends on the concrete value and
its contents: [UntypedObjectValue](UntypedObjectValue.cs) currently throws when
asked to serialize.

For host-backed aggregates, snapshot versus re-fetch behavior and relationship
representation can require a host-specific policy. A historical example is
[microsoft/Power-Fx-Dataverse#208](https://github.com/microsoft/Power-Fx-Dataverse/issues/208),
linked from [PR #1564](https://github.com/microsoft/Power-Fx/pull/1564): Cards needed
a shallow record snapshot rather than a lookup-by-ID expression. The requirement
excluded some relationships and represented others using keys and type
information. Re-fetching a record later is not the same as restoring its earlier
value, and traversing an entire relationship graph is not a suitable default.

That issue documents a particular host's historical requirements, not a universal
record/table serialization policy or proof of its current implementation. Do not
generalize the base serializer's field/row traversal into a guarantee that every
host-backed value can be stored and restored without additional context.

## Extending values

Maintainer-stated: hosts extend values only by subclassing `RecordValue` and
`TableValue`, the composite types. Extending primitives has no benefit, so the
`FormulaValue` constructor is `internal`. `UntypedObjectValue` is different: it
wraps a public `IUntypedObject` instead of being subclassed. That was the original
implementer's choice, not a design principle, and changing it now would be a
breaking API change. Do not use it as a model for new extension points.

`ToObject()` is reliable for primitives but not for compound values; it should
have been a `TryToObject()` that can fail. Do not build new semantics on it.

### Equality

`FormulaValue` does not override `Equals` or `GetHashCode`, so C# equality is
reference equality. Maintainer-stated: do not use `.Equals`; if comparison is
needed, add an explicit comparison API. This matters most for derived
`RecordValue`/`TableValue` types, which can refer to arbitrary virtual objects.
Any such comparison must agree with the interpreter's `=` operator.

Current behavior, not intent: the IR chooses `=` per type (`EqText`,
`EqDecimals`, `EqPolymorphic`, and so on), and the interpreter implements most of
them with `RuntimeHelpers.AreEqual`, which uses `ToObject().Equals`. A
`$$$ coercion` comment marks it as unfinished. Records and tables cannot be
compared with `=` (the binder rejects it); `EqPolymorphic` compares primary keys.
Reusing this helper would inherit the `ToObject` weakness above.

Open question: whether Text `=` is intended to be case-sensitive is unresolved.
`"a" = "A"` currently returns `false` in a default `RecalcEngine`, and no shared
test covers it. Mike or Greg must decide, since a test would define language
behavior.

## Tests

Use shared [expression tests](../../../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/README.md)
for observable blank/error/record/table behavior.
[SerializationTests](../../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SerializationTests.cs)
cover expression serialization, and
[SymbolValueTests](../../../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SymbolValueTests.cs)
exercise host values through runtime storage. Test custom value adapters through
the public access path, where schema projection and contract validation occur.
