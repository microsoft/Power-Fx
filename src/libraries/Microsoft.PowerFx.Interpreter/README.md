# Interpreter: execute compiled Fx

This library is the C# execution backend. [Core](../Microsoft.PowerFx.Core/README.md)
parses, binds, and translates formulas without evaluating them. The interpreter
consumes the resulting IR using runtime values and host-provided services.

## The evaluation path

```text
Engine.Check -> CheckResult.GetEvaluator -> ParsedExpression
             -> EvalAsync -> fresh EvalVisitor -> IR nodes -> FormulaValue
```

[CheckResultExtensions.GetEvaluator](ParsedExpression.cs) applies IR, captures
the compilation's symbol environment, and creates a `ParsedExpression`. For a
`RecalcEngine`, it also captures the engine's globals.

On each `EvalAsync`, the evaluator composes runtime values with that environment,
layers evaluation services, and creates a fresh [EvalVisitor](EvalVisitor.cs) and
`SymbolContext`. Reusing compiled IR does not mean reusing a visitor's current
scope or cancellation token. See the [environment guide](Environment/README.md).

```csharp
using System.Threading;
using Microsoft.PowerFx;

var engine = new RecalcEngine(new PowerFxConfig(Features.PowerFxV1));
var check = engine.Check("If(false, 1/0, 2)");
check.ThrowOnErrors();
var evaluator = check.GetEvaluator();
var value = await evaluator.EvalAsync(CancellationToken.None);
```

The result is 2. Binding checks the branches; runtime evaluation does not execute
the unselected division. See [binding walkthroughs](../Microsoft.PowerFx.Core/Binding/Walkthroughs.md).

## What the visitor executes

IR already specifies the selected function, typed operators, explicit
conversions, and scope references. The visitor must implement those decisions,
not resolve source names or infer types again.

For a normal call, `EvalVisitor.Visit(CallNode)` evaluates eager arguments in
sequence and wraps lazy ones in `LambdaFormulaValue` objects capturing the
visitor/context. The chosen invoker then controls if, when, and in which row
context those lazy arguments execute. `Set` and property-setting have dedicated
paths because their targets are not ordinary eager values.

Runtime row access follows the IR's scope symbols, not a dictionary rebuilt from
alias spellings. Global access uses the compiled symbol identity and the
corresponding runtime values. See [IR](../Microsoft.PowerFx.Core/IR/README.md) and
[function implementations](Functions/README.md).

## Recalculation is a separate capability

[RecalcEngine](RecalcEngine.cs) combines the compiler with interpreter-supported
functions, global variables, and formulas. `UpdateVariable` updates typed storage;
formula dependencies and the update event drive
[RecalcEngineWorker](RecalcEngineWorker.cs), which recalculates dependents and
dispatches update callbacks.

Evaluating a checked expression is not the same operation as registering a
reactive formula. Avoid adding recalc graph state to ordinary evaluator objects,
or assuming an evaluation creates a persistent dependency subscription.

## Errors, cancellation, and host failures

Language errors are values (`ErrorValue`), including typed errors and multiple
contained errors. They are distinct from broken host contracts and control-flow
exceptions. `ParsedExpression` translates specific custom-function/max-depth
exceptions to error values; it does not catch every exception. Do not blanket-
catch host failures or cancellation and return blank.

`EvalVisitor.CheckCancel` checks the token and calls `Governor.Poll()`. New loops
and expensive operations must preserve cooperative cancellation and resource
checks. A default `Governor` imposes no automatic hard resource limit; hosts can
supply one. Forward cancellation through asynchronous host calls and keep the
existing `ConfigureAwait(false)` pattern.

The host controls execution. Do not introduce internal parallelism, for example
`Task.WhenAll`, to evaluate branches or rows. It can change ordering, side effects,
resource behavior, and the host's concurrency contract. Shared evaluators do not
make mutable values/services thread-safe. See the
[threading design](https://github.com/microsoft/Power-Fx/discussions/1551).

## Choosing the right regression

Host-independent behavior belongs in the shared
[expression tests](../../tests/Microsoft.PowerFx.Core.Tests.Shared/ExpressionTestCases/README.md),
not only a C# API test.
[FileExpressionEvaluationTests](../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/FileExpressionEvaluationTests.cs)
runs these against several feature/numeric configurations. Tests are embedded
resources: rebuild after modifying a `.txt` file; `--no-build` would run the old
copy.

Use [RecalcEngineTests](../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/RecalcEngineTests.cs)
and [RecalcEngineAsyncTests](../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/RecalcEngineAsyncTests.cs)
for API and async integration,
[SymbolValueTests](../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/SymbolValueTests.cs)
for runtime environments, and
[ThreadingTests](../../tests/Microsoft.PowerFx.Interpreter.Tests.Shared/ThreadingTests.cs)
for concurrency contracts. A test of evaluation alone does not establish that
the compiler emits correct IR for other backends.
