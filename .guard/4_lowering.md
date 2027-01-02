# Lowering the C# `guard` statement

[Concept](1_concept.md) · [Examples](2_examples.md) · [Diagnostics](3_diagnostics.md) · **Lowering** · [Implementation plan](5_implementation-plan.md) · [Proposal](6_proposal.md)

Lower a `guard` by branching **over the `else` body when the condition evaluates as true**. Evaluate the condition once each time execution reaches the guard. If the Boolean test returns false, execution enters the body. If it throws, the exception propagates without entering the body.

For a valid guard, the compiler has already established that the `else` body cannot complete normally, so there is no need to insert a `return`, a `throw`, or a second branch at its end.

- [Equivalent control flow](#equivalent-control-flow)
- [Binding, flow analysis, and diagnostics](#before-lowering)
- [Proposed Roslyn implementation](#proposed-roslyn-implementation)
- [Worked examples](#worked-examples)
- [Verification](#verification)

## Equivalent control flow

Consider a guard with a single statement:

```csharp
guard (order.IsPaid) else return;

Ship(order);
```

The [execution rules](6_proposal.md#execution) give it the same control flow as the following C#:

```csharp
if (order.IsPaid)
{
}
else
{
    return;
}

Ship(order);
```

This is a model for reasoning about the code, not a source rewrite. The compiler need not construct an empty block or move `Ship(order)` into a new scope. The lowered control flow is simpler:

```text
    GotoIfTrue order.IsPaid, afterGuard
    return
afterGuard:
    Ship(order)
```

`GotoIfTrue` and `afterGuard` are pseudocode for a compiler-generated conditional branch and its target. The target is the point immediately after this guard, not the end of the enclosing block. If the guard is the last statement in a loop body, for example, success proceeds to the loop's usual next step.

### Why not negate the condition?

For a `bool`, `if (!order.IsPaid) return;` would work too. That is not a general lowering rule. A type can supply `operator true` and `operator false` without supplying `operator !`. Even when `!` exists, it need not complement the original test.

For example, when `value` is `SqlBoolean.Null`, neither `value` nor `!value` tests as true. `guard (value) else return;` must return, whereas `if (!value) return;` would continue. Calling `operator false` to decide whether to enter the `else` body would also give the wrong result.

Use the [same Boolean test as `if`](2_examples.md#conditions-with-overloaded-operators). Choose the direction of the branch **after binding** rather than introducing another operator.

## Before lowering

### Binding, scope, and flow analysis

Keep the guard recognizable until its [diagnostics](3_diagnostics.md) have been checked. Bind the condition once as a C# Boolean expression and bind the `else` body as an embedded statement in its original context. In particular, a guard does not introduce a new loop, `switch`, or function for an exit to target.

Binding needs to cover more than `Binder.BindIfStatement`:

- In `LocalScopeBinder` and `ExpressionVariableFinder`, collect variables declared in the condition of a [block-level guard](2_examples.md#declaring-an-out-variable) for the enclosing block. Do not collect declarations from its `else` body.
- In `LocalBinderFactory`, give a guard used as an [embedded statement](2_examples.md#scope-in-an-unbraced-if) its own embedded-statement scope, just as for `if`. Its condition variables do not extend beyond that statement.
- Bind the `else` body in its own context. A block has its usual block scope. An expression variable declared in an unbraced `return` or `throw` belongs to that embedded statement, not the enclosing block.

Analyze the condition as for `if (condition) { } else ...`:

- Use the state when true for the successful path.
- Use the state when false on entry to the `else` body. Track each exit from that body at its actual destination.
- Join the true state with any normal exit from the `else` body. For a valid guard, only the true state contributes to the guard's end point. A [label after the guard](3_diagnostics.md#bypassing-a-guard) can have other incoming branches.

This distinction matters for [variable scope and definite assignment](2_examples.md#variables-scope-and-flow-analysis). Lowering must preserve the original locals and their scopes, not introduce a block around the condition and the `else` body that hides a variable from later statements.

### Flow analysis versus guard reachability

Ordinary reachability, definite assignment, and nullable analysis use the [actual incoming state](6_proposal.md#reachability-and-transfers-of-control). For example, `guard (true) else LogWarning();` has an unreachable failure body. A semantic-model query on that body should report both its start and end points as unreachable.

`GUARD001` asks a different question: could `LogWarning();` complete normally **if entered**? It could, so the compiler must report `GUARD001` on `else` even though the semantic model reports an unreachable end point. Roslyn's existing `RegionReachableWalker` inherits incoming reachability and cannot answer the guard-specific question unchanged.

Use a dedicated reachability-only check for each guard body, or extend the existing analysis with an explicit reachable-entry mode. Prefer reusing the containing member's bound control-flow context while overriding only the guard body's entry state. This retains the containing label and region information: jumps to labels outside the body leave its region rather than being mistaken for normal completion, while jumps to labels inside the body still participate in reachability.

Seed the check with a reachable state at the body entry, apply ordinary C# reachability rules within the body, and report only whether its end point can be reached. Keep the check's state and diagnostics separate from the method's normal flow analysis. It should not emit unrelated unreachable-code warnings or change definite assignment or nullable state. Preserve normal treatment of constant conditions, loops, returns, throws, `yield break`, and jumps to labels within the body.

### Guard-specific checks

Perform both checks on the bound, source-level control flow before `LocalRewriter` replaces the guard with compiler-generated branches. They must run during compilation and not depend on code generation or successful emission. In particular, run `GUARD001` before `FlowAnalysisPass.Rewrite` appends an implicit method return: an implicit return after the guard cannot make its `else` body valid.

| Check | What to inspect |
|---|---|
| [`GUARD001`](3_diagnostics.md#guard001-the-else-body-can-complete-normally) | Can the `else` body reach its end point **assuming it is entered**? Use ordinary C# reachability within the body, even if the guard is unreachable or its condition is always true. |
| [`GUARD002`](3_diagnostics.md#guard002-a-goto-leaves-the-else-body) | Does a source `goto`, `goto case`, or `goto default` have a resolved target outside a guard's `else` body containing the jump? Check unreachable jumps too, and report at most once per jump. |

Check each [nested guard](3_diagnostics.md#fall-through-in-a-nested-guard) independently. When checking the outer body, use the inner guard's actual condition and branches. Assume entry to the inner `else` body only when checking that body itself. For example, `guard (false) else return;` at the end of an outer body leaves no success path to that body's end point. [Skip a missing body](3_diagnostics.md#parsing-and-diagnostic-recovery), not a written empty statement or block.

For `GUARD002`, stop at the enclosing function boundary. Check guards inside local functions and lambdas independently of enclosing guards. Leave unresolved targets to ordinary binding diagnostics. Neither the generated success branch nor branches for `break` and `continue` are source jumps. Conversely, an [internal jump can still allow fall-through](3_diagnostics.md#an-internal-jump-that-still-allows-fall-through).

## Proposed Roslyn implementation

### Bound representation

Introduce a `BoundGuardStatement` with a `BoundExpression Condition` and a `BoundStatement ElseStatement`. Retain the original guard syntax for diagnostics, instrumentation, and debugging. Like `BoundIfStatement`, mark the node `DoesNotSurvive="LocalRewriting"` in `BoundNodes.xml`.

Reuse `Binder.BindBooleanExpression` and the embedded-statement binding used by `BindIfStatement`; this also preserves conversions, user-defined `operator true`, and dynamic condition binding. Add the syntax and bound-node handling required by local binder creation, expression-variable discovery, visitors, and flow analysis. In `AbstractFlowPass`, follow the conditional state split used by `VisitIfStatement`, with no work on the true path. Keep the ordinary flow join for error recovery rather than assuming an invalid `else` body always exits.

### Operation tree and analyzer support

Roslyn currently represents an `if` statement as `IConditionalOperation`. Prefer to expose a guard using that existing operation shape rather than add a new public `IGuardOperation` in the initial implementation:

```text
IConditionalOperation
    Condition: guard condition
    WhenTrue: implicit empty IBlockOperation
    WhenFalse: operation for the source else body
```

The implicit block supplies the required `WhenTrue` without introducing a source scope or an emitted block. This reuses the public operation API; the guard still needs its own public syntax node. Associate the conditional operation with that syntax so analyzers can distinguish a guard from an `if`. [Check consumers and control-flow graphs](5_implementation-plan.md#phase-4-expose-the-guard-through-semantic-apis) before deciding whether a separate operation interface is needed.

### Local rewriting

Add `LocalRewriter.VisitGuardStatement`. Use the same shape as an `if` without an `else`, but reverse the branch direction. An `if` skips its body on **false**; a `guard` skips its `else` body on **true**.

```text
condition = VisitExpression(node.Condition)
body = VisitStatement(node.ElseStatement)
afterGuard = fresh label

BoundStatementList
    BoundConditionalGoto(condition, jumpIfTrue: true, afterGuard)
    body
    hidden sequence point
    BoundLabelStatement(afterGuard)
```

This sketch omits syntax arguments and instrumentation. Allocate a distinct label for each guard, including [nested guards](2_examples.md#nested-guards). Leave the rewritten body in place, including its local declarations, labels, and exception-handling regions. Statements after the guard remain siblings in the enclosing statement list.

The existing `LocalRewriter.VisitIfStatement` expects `IfStatementSyntax`, and its instrumentation uses the `if` keyword. Do not pass it a synthetic `BoundIfStatement` carrying guard syntax. Keep a guard-aware visitor, but consider factoring the one-arm conditional-goto/label construction into a helper that accepts the branch sense. Existing `if` callers continue to jump on false; the guard caller jumps on true.

### Debugging and emission

Give `guard (condition)` a visible sequence point from the `guard` keyword through the closing `)`. The `else` token is part of the header but not part of this sequence point. Preserve the `else` body's normal sequence points, and hide the generated boundary before the success label. Stepping over a successful guard should reach the next executable statement without stopping on a synthetic empty block or label.

Use guard-aware instrumentation for the condition and conditional branch. Follow the existing `if` hooks for Edit and Continue, including a condition sequence point that allows remapping while a call in the condition is active without evaluating it again. For code coverage, attribute the condition hit to the condition's syntax, as `SyntaxForSpan` does for `if`; a successful guard must not mark the `else` body as executed. The synthetic continuation is not a separate source statement.

After local rewriting, `EmitConditionalGoto` can use `JumpIfTrue` just as it does for other conditional branches. No guard-specific IL instruction, runtime helper, or Boolean temporary is required. The emitter can fold constants, invert branch instructions, or combine branches as long as observable evaluation and control flow are preserved.

### Example IL

Compiling the ordinary C# `if`/`else` form of [`ParseOrDefault`](6_proposal.md#summary) in Release mode can produce the following IL (the branch target is symbolic):

```il
    ldarg.0
    ldloca.s 0
    call bool [System.Private.CoreLib]System.Int32::TryParse(string, int32&)
    brtrue.s afterGuard
    ldc.i4.m1
    ret
afterGuard:
    ldloc.0
    ret
```

The result is consumed by the branch without a second Boolean local. This is illustrative, not a required instruction sequence; verify branch targets and calls rather than a particular opcode.

## Worked examples

### Short-circuiting and `out` variables

```csharp
guard (args.Length > 0 && int.TryParse(args[0], out var port)) else
{
    LogInvalidPort();
    return;
}

Connect(port);
```

For these built-in Boolean operands, the conditional branch can expand to:

```text
    GotoIfFalse args.Length > 0, invalid
    GotoIfTrue int.TryParse(args[0], out port), afterGuard
invalid:
    LogInvalidPort()
    return
afterGuard:
    Connect(port)
```

With no arguments, execution skips both `args[0]` and `TryParse`. Otherwise, `TryParse` runs once. Only a successful parse reaches `Connect`, where `port` is definitely assigned. If evaluating the condition throws, the exception propagates without calling `LogInvalidPort`.

The guard rewriter should leave this expansion to the existing expression and branch machinery. Splitting `&&` or `||` itself would risk changing the behavior of overloaded operators.

### Exits, cleanup, and suspension

```csharp
foreach (var item in items)
{
    try
    {
        guard (await ValidateAsync(item)) else continue;
        Process(item);
    }
    finally
    {
        Cleanup(item);
    }
}
```

Place the success label immediately before `Process(item)`, **inside the `try`**. On failure, `continue` targets the enclosing loop. The existing cleanup machinery runs `Cleanup(item)` before the next iteration. On success, it runs after `Process(item)`. If validation throws, cleanup still runs, but the `continue` does not.

Leave the conditional branch and its body to the existing async and iterator rewriters. `SpillSequenceSpiller.VisitConditionalGoto` rewrites an awaited condition while retaining the branch target and sense. If validation suspends, resume at the `await` and branch on its result without calling `ValidateAsync` again. An `await` in the `else` body likewise resumes within that body. In an iterator, preserve `yield break` as an iterator exit; `yield return` alone merely suspends execution and [does not prevent fall-through](3_diagnostics.md#other-ways-to-reach-the-end-point).

## Verification

Use `if (condition) { } else ...` as the comparison for valid programs, not `if (!condition) ...`. See the [integration and validation steps](5_implementation-plan.md#integration-and-validation) for the corresponding Roslyn test suites.

| Area | Expected result |
|---|---|
| Evaluation | Side-effecting operands run in the same order and the same number of times. A skipped operand never runs. |
| Boolean tests | A type without `operator !` works. `SqlBoolean.Null` enters the `else` body. |
| Dynamic conditions | Dynamic truth testing has the same behavior as an `if` condition. |
| Flow analysis | The [valid examples](2_examples.md#variables-scope-and-flow-analysis) compile; the [invalid reads](3_diagnostics.md#definite-assignment-on-each-path) produce `CS0165`; `out` parameters remain assigned on all returning paths. |
| Guard diagnostics | Constant conditions and unreachable guards do not suppress either guard check; invalid guards receive diagnostics without requiring emission. Generated branches never produce `GUARD002`. |
| Control flow | Nested guards have independent continuations. `break`, `continue`, `return`, `throw`, and `yield break` retain their normal targets and cleanup behavior. |
| Code generation | Inspect Release IL for a simple guard and a short-circuiting guard. Check branch targets, calls, and redundant tests or jumps, not a particular choice of branch opcode. |
| Debugging and coverage | Check Debug sequence points for both paths, condition coverage, and Edit and Continue remapping. The generated continuation does not introduce a visible stop. |
| Operations and analyzers | The operation tree uses `IConditionalOperation` with an empty true arm and the failure body as its false arm; analyzer consumers can identify guard syntax. |
