# Lowering the C# `guard` statement

**Recommendation:** Keep `guard` distinct through binding and flow analysis. In Roslyn's local rewriter, branch on the **true** result of the already bound condition to a fresh label immediately after the `else` body. On failure, execute the body as written.

The [core semantics](idea.md#core-semantics) define when execution can continue after a guard. The [examples](examples.md) illustrate the observable behavior, and the [diagnostics](diagnostics.md) explain which failure bodies the compiler should reject.

## From source to control flow

```csharp
static int ParseOrDefault(string input)
{
    guard (int.TryParse(input, out var value)) else return -1;
    return value;
}
```

For a valid guard, the equivalent control flow in existing C# is:

```csharp
static int ParseOrDefault(string input)
{
    if (int.TryParse(input, out var value)) { } else return -1;
    return value;
}
```

The empty success block explains the semantics. The compiler need not construct that block, introduce a second jump around the failure body, or move the rest of the method into a new scope. The lowered shape is simply:

```text
    goto afterGuard if TryParse(input, out value) is true
    return -1
afterGuard:
    return value
```

Evaluate the condition exactly once each time execution reaches the guard. If evaluation throws, the exception propagates normally; the `else` body runs only when the test completes and returns false.

`return value` is still the next statement in the enclosing block. The label denotes the end point of the guard even when there is no next statement.

### Why not `if (!condition)`?

Changing which result takes a branch is not the same as applying a C# operator to the source expression. The [`CheckResult` example](examples.md#conditions-with-overloaded-operators) defines `operator true` and `operator false` without defining `operator !`. Even when `!` exists, it need not invert the truth test.

For example, `guard (value) else return;` must return for `System.Data.SqlTypes.SqlBoolean.Null`. Its `operator true` returns `false`. Testing `!value` instead would test `Null` again and skip the return. Testing `operator false` directly would also skip the return.

Bind the condition once with `Binder.BindBooleanExpression`, as for `if`. This preserves implicit conversions to `bool`, user-defined truth tests and dynamic binding. Lowering consumes the resulting Boolean expression without binding another operator. Operators already present *inside* the condition, including overloaded `&&` and `||`, retain their ordinary semantics.

## What must happen before lowering

### Preserve the source statement

Represent the guard as a `BoundGuardStatement` with a bound `Condition`, a bound `ElseStatement` and the original guard syntax. Bind the body as an embedded statement in its existing context. The guard introduces no loop, function, exception region or scope around the statements that follow it.

This representation keeps the `guard`, `else` and user-written jump locations available for diagnostics and instrumentation. Like `BoundIfStatement` in `BoundTree\BoundNodes.xml`, the node should not survive local rewriting.

### Analyze both branches

Use the same condition split as `AbstractFlowPass.VisitIfStatement`. Save `StateWhenTrue`, visit the failure body under `StateWhenFalse`, then join its normal exit state with the saved state. For a valid guard, the failure body has no reachable normal exit, so only the true state contributes to the guard's end point. Branches such as `break` and `continue` still contribute to their actual targets.

```csharp
guard (args.Length > 0 && int.TryParse(args[0], out var port)) else return;
Connect(port);
```

`port` belongs to the enclosing scope. The false state cannot assume that `TryParse` ran, but the true state can. With `skipValidation || TryValidate(input, out var error)`, the opposite applies: `error` is definitely assigned on failure, not necessarily on success. Preserve the same branch-specific information for pattern variables, conditional access and nullable annotations such as `[NotNullWhen(true)]`.

Do not replace the source condition with a synthesized Boolean local before flow analysis. Knowing that a temporary is true is not generally enough to recover which operands ran or which variables are non-null. Later rewriting may introduce temporaries for evaluation, suspension or debugging.

### Validate the failure body independently

Both guard diagnostics must be available without emitting a method.

- **GUARD001:** Report on `else` if the end point of the failure body is reachable from its entry. Assume the body is entered, even for `guard (true)` or an unreachable guard. Keep this assumption separate from the actual incoming flow state: it must not make dead code live for ordinary warnings, definite assignment or nullable analysis.
- **GUARD002:** During binding, reject every source `goto` in the failure body, regardless of reachability or target. Otherwise a jump could reach the code after the guard on failure without falling through. This restriction does not apply to the `BoundConditionalGoto` generated for success or to branches generated for structured exits.

`ControlFlowPass.VisitSwitchSection` is a useful precedent for checking an end point. Check the source body before `FlowAnalysisPass.Rewrite` can append an implicit method return. That return is outside the guard and cannot satisfy GUARD001, even at the end of a `void` method. Do not append a `return` or `throw` to the body.

## Local rewriting

An ordinary `if` without an `else` skips its body on **false**. A guard skips its body on **true**. `BoundConditionalGoto` already represents that choice with its `JumpIfTrue` field.

The proposed `LocalRewriter.VisitGuardStatement` would call `VisitExpression` on the condition and `VisitStatement` on the failure body. With instrumentation omitted, the resulting bound tree would look like this:

```text
BoundStatementList
    BoundConditionalGoto(Condition: rewrittenCondition, JumpIfTrue: true, Label: afterGuard)
    rewrittenElseStatement
    BoundSequencePoint.CreateHidden()
    BoundLabelStatement(afterGuard)
```

Allocate a fresh `GeneratedLabelSymbol` for each guard. A `BoundStatementList` expands one statement into several without introducing a block scope. A source block in the `else` body retains its own scope. No unconditional jump is needed at the end of the body: the compiler has already established that control cannot reach it.

### Reusing `if` lowering

Passing a `BoundIfStatement` with guard syntax to `LocalRewriter.VisitIfStatement` would not work as is. The visitor and its debugger instrumentation cast the syntax to `IfStatementSyntax`. Its two-arm rewrite also introduces an alternative label and a jump for the empty success arm that a guard does not need.

Use a dedicated guard visitor so that each statement can instrument its own condition and branch. The visitors can still share the one-arm sequence from `RewriteIfStatement` in `Lowering\LocalRewriter\LocalRewriter_IfStatement.cs` by letting the caller specify whether to jump on true or false. Existing callers would continue to jump on false.

### Exits, cleanup and suspension

The success label is the only new target the guard needs. Rewrite the failure body in place so that its statements keep the targets and cleanup rules they already have.

- **Exits:** A `break` or `continue` still targets the enclosing construct. A `return` inside a lambda or local function exits that function. Different paths can use different exits, and a non-completing loop needs no synthetic exit.
- **Loop retries:** In the [reader example](examples.md#retrying-with-a-loop), `continue` returns to the loop condition, which reads a new line. It does not resume after the failed guard.
- **Cleanup:** In the [`try`/`finally` example](examples.md#cleanup-with-tryfinally), the success label stays inside the `try`, before `Process()`. Success does not trigger cleanup early. A failure `return` leaves the `try` and runs `finally` as usual. The same applies to disposal when leaving a `using` block.
- **Suspension:** For `guard (await ValidateAsync(input)) else ...`, branch on the awaited result without restarting validation on resumption. `SpillSequenceSpiller.VisitConditionalGoto` already rewrites the condition while preserving the target and branch sense. An `await` or `yield return` in the body can resume there, so neither alone is an exit. `yield break` ends the iterator.

By the time `MethodCompiler` runs closure conversion and iterator or async rewriting, the guard has become ordinary control flow. Captured locals and values needed across suspension points follow the same rules as in the equivalent `if`.

## Debugging and coverage

Follow the `if` instrumentation pattern, using the original guard syntax:

- Give the conditional branch a visible sequence point from `guard` through the closing `)`. The required `else` is part of the guard header but not part of this sequence point. Stepping on success should go to the next source statement; on failure it should enter the body. Keep the body's ordinary sequence points and hide the generated boundary before the label.
- Use the equivalent of `DebugInfoInjector.AddConditionSequencePoint` for Edit and Continue. This allows remapping when a call in the condition is active during an edit, without evaluating the condition again.
- In `CodeCoverageInstrumenter`, attribute the condition hit to the condition's syntax, as `SyntaxForSpan` does for `if`. A successful test must not mark the failure body as executed.

## Expected code generation

`EmitConditionalGoto` in `CodeGen\EmitStatement.cs` passes `JumpIfTrue` to `EmitCondBranch`. No guard-specific IL instruction, runtime helper or metadata is needed.

For comparison, compiling the **ordinary C# `if`/`else`** version of `ParseOrDefault` above in Release mode produced this IL, with a symbolic label for the branch target:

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

The call writes `value` to local 0. The branch consumes the Boolean result directly, without a second local. The lowering does not require a particular opcode. Short-circuiting or pattern matching can require several branches, and a constant condition can eliminate a branch entirely **after** validation.

## Verifying the lowering

Compare valid guards with their positive `if`/`else` equivalents, and test the two failure-body restrictions separately.

| Case | Expected result |
| --- | --- |
| Side-effecting operands in `A() && (B() || C())` | The same calls in the same order, with skipped operands never evaluated. |
| `CheckResult`, `SqlBoolean.Null` and a dynamic condition | The same truth test as `if`, with no additional operator calls. |
| Short-circuited `out` arguments, patterns and nullable references | The same assignment and null states on each path, including assignment of `out` parameters on early returns. |
| Constant or unreachable guard with a body that can fall through | GUARD001 is still reported without requiring emit. |
| Any source `goto` in a failure body | GUARD002 is reported without requiring emit. |
| Retry with `continue` | The loop reads the next line without using the failed parse result. |
| Consecutive guards | Normal completion of one guard leads to the next test. |
| Cleanup, asynchronous failure and iterator exits | Cleanup runs in the same order, a faulted condition skips failure handling, and resumption does not repeat the test. |
| Debug and Release builds | Check stepping and coverage against source spans, and compare optimized IL for redundant tests or jumps. |
