# C# `guard` diagnostics

[Concept](1_concept.md) · [Examples](2_examples.md) · **Diagnostics** · [Lowering](4_lowering.md) · [Implementation plan](5_implementation-plan.md) · [Proposal](6_proposal.md)

The [two compile-time restrictions](6_proposal.md#compile-time-restrictions) introduce two errors. The identifiers below are placeholders for discussion, not assigned C# diagnostic numbers.

Start with the control flow of `if (condition) { } else ...`. Test the condition directly, not by rewriting it as `!condition`: a type can define [`operator true` without `operator !`](2_examples.md#conditions-with-overloaded-operators). A guard adds two independent checks:

| ID | Proposed message | Report on |
|---|---|---|
| [`GUARD001`](#guard001-the-else-body-can-complete-normally) | The `else` body of a `guard` statement cannot complete normally. | The `else` keyword |
| [`GUARD002`](#guard002-a-goto-leaves-the-else-body) | A `goto` statement cannot transfer control outside the `else` body of a `guard` statement. | The offending `goto` keyword |

The same body can [fail both checks](#when-both-checks-fail). Neither check replaces [existing C# diagnostics](#existing-c-diagnostics). For incomplete statements, see [parsing and diagnostic recovery](#parsing-and-diagnostic-recovery).

## GUARD001: The `else` body can complete normally

**Assume execution enters the `else` body.** Apply the [C# reachability rules](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/statements#132-end-points-and-reachability) within that body. If its end point is reachable from its entry, report `GUARD001` once on the `else` keyword, not on the closing brace. The same rule applies to a single statement and a block.

```csharp
guard (order.IsPaid) else RequestPayment(order); // GUARD001

Ship(order);
```

If `RequestPayment` returns, execution would continue to `Ship(order)`. To stop processing an unpaid order, use `else { RequestPayment(order); return; }`. If execution should continue on both paths, use an `if` instead.

### Only some paths exit

```csharp
guard (order.IsPaid) else // GUARD001
{
    if (order.IsCancelled) return;
    RequestPayment(order);
}
```

The `return` handles cancelled orders only. For any other unpaid order, execution can reach the end of the block.

### Fall-through in a nested guard

```csharp
guard (order.IsPaid) else // GUARD001
{
    guard (order.IsCashOnDelivery) else return;
    AddCollectionInstructions(order);
}
```

The inner `else` body exits, but the inner guard can succeed. That path reaches the end of the outer body. Only the outer `else` receives `GUARD001`. Compare the [valid nested guards](2_examples.md#nested-guards).

The distinction is especially clear when the inner condition is constant. Consider `guard (ready) else { ... }` with just one nested guard in the block:

| Nested statement | `GUARD001` | Reason |
| --- | --- | --- |
| `guard (false) else return;` | Neither guard | The inner guard always takes the `return`. |
| `guard (true) else return;` | Outer guard only | Inner success reaches the end of the outer block. |
| `guard (true) else LogFailure();` | Both guards | Inner success still reaches the end of the outer block. The inner body could also complete normally if entered. |

These results concern `GUARD001` only. [Ordinary warnings](#warnings) use actual reachability.

### An internal jump that still allows fall-through

```csharp
guard (ready) else // GUARD001 only
{
    goto Failure;

Failure:
    LogFailure();
}
```

The target is inside the `else` body, so the jump is allowed. Execution can still reach the end of the body after `LogFailure()` returns.

### Unreachable guards and `else` bodies

```csharp
guard (true) else LogWarning(); // GUARD001
guard (true) else return;       // No GUARD001
```

Neither `else` body runs, but only `LogWarning();` can complete normally if entered. Check the body the same way if the guard itself is unreachable. This [assumed entry](4_lowering.md#flow-analysis-versus-guard-reachability) is local to `GUARD001`; it does not change which statements are reachable for [ordinary C# warnings](#warnings).

### A guard at the end of a method

```csharp
static void Process(bool ready)
{
    guard (ready) else { } // GUARD001
}
```

The empty block can complete normally. The implicit return at the end of the `void` method is outside the block and does not satisfy the guard.

### Other ways to reach the end point

| `else` body | Why it can complete normally |
|---|---|
| `{ }` | The empty block falls through immediately. |
| `Fail();` where `Fail` is marked `[DoesNotReturn]` | The attribute affects nullable flow analysis, not end point reachability. |
| `await LogFailureAsync();` | Execution can resume after the `await`. |
| `yield return 0;` | The iterator can resume after yielding the value. |
| `{ while (true) { break; } }` | The `break` exits the inner loop, not the `else` body. |

An explicit exit statement is not required. For example, `while (true) { }` has an unreachable end point and does not produce `GUARD001`. Compare [a loop in the body](2_examples.md#an-else-body-without-an-explicit-exit) with [a call to a helper containing the same loop](2_examples.md#calling-a-helper-marked-doesnotreturn).

## GUARD002: A `goto` leaves the `else` body

The resolved target of a `goto`, `goto case`, or `goto default` must remain inside [every guard failure body containing the jump](6_proposal.md#a-goto-cannot-leave-a-failure-body) in the same function. Check the target even if the jump or the guard is unreachable. Report the error **once per `goto` keyword**, regardless of how many `else` bodies the jump leaves.

```csharp
guard (order.IsPaid) else goto ShipOrder; // GUARD002

ShipOrder:
    Ship(order);
```

The jump bypasses the end of the `else` body, so `GUARD001` does not apply. Without `GUARD002`, an unpaid order could still reach `Ship(order)`.

### Retrying with a backward jump

```csharp
Retry:
    var input = ReadInput();
    guard (IsValid(input)) else goto Retry; // GUARD002

    Process(input);
```

Even though the retry would evaluate the guard again, `Retry` is outside the `else` body. Use a [loop with `continue`](2_examples.md#retrying-with-a-loop) instead.

### Jumping to an enclosing `switch` section

```csharp
switch (command)
{
    case "ship":
        guard (order.IsPaid) else goto default; // GUARD002
        Ship(order);
        break;
    default:
        LogRejectedCommand();
        break;
}
```

The `default` label belongs to the enclosing `switch`. In contrast, a jump between sections of a [`switch` nested inside the `else` body](2_examples.md#jumping-within-the-else-body) is allowed. The end point of the `else` body must still be unreachable.

### Nested bodies and unreachable jumps

| Jump | Expected result |
|---|---|
| `{ goto Stop; Stop: return; }` | Valid. The target is inside the `else` body. |
| `{ if (false) goto Done; return; }` where `Done` is outside the body | `GUARD002` even though the jump is unreachable. |
| A jump from an inner guard's `else` body to a label in the outer `else` body but outside the inner one | `GUARD002` because the jump leaves the inner body. |
| A jump out of both the inner and outer `else` bodies | One `GUARD002`, not two. |
| A jump between labels within a local function or lambda declared in the `else` body | No `GUARD002` for the enclosing guard. Ordinary C# rules apply within the function. |
| `goto Missing;` with no such label in scope | `CS0159` only. There is no resolved target to check. |

## When both checks fail

```csharp
guard (ready) else // GUARD001
{
    if (skip) goto Done; // GUARD002
    LogFailure();
}

Process();

Done:
    Cleanup();
```

When `skip` is true, the jump leaves the `else` body. When `skip` is false, execution can reach `Process()` after logging. Report both errors.

## Existing C# diagnostics

Use the same diagnostics and source locations as for the corresponding `if` statement. A valid exit from the guard can still be invalid in its enclosing context.

| Example | Existing diagnostic | Report on |
|---|---|---|
| `guard (count) else return;` where `count` is an `int` | `CS0029`: No implicit conversion from `int` to `bool`. | `count` |
| `guard (flag) else return;` where `flag` is a `bool?` | `CS0266`: An explicit conversion to `bool` is required. | `flag` |
| `guard (ready) else continue;` outside a loop | `CS0139`: No enclosing loop to continue. | `continue;` |
| `guard (ready) else goto Missing;` with no such label in scope | `CS0159`: No such label in scope. | `Missing` |
| A `return` that leaves a `finally` block | `CS0157`: Control cannot leave a `finally` block. | `return` |
| `return;` in a method returning `int` | `CS0126`: A return value is required. | `return` |
| An ordinary `return;` in an iterator | `CS1622`: Use `yield break;` to end iteration. | `return` |
| Reading an `out var` local when short-circuiting may have skipped the call | `CS0165`: Use of an unassigned local variable. | The read of the variable |
| Returning before assigning an `out` parameter | `CS0177`: The `out` parameter must be assigned before returning. | The return statement |

### Definite assignment on each path

The [valid `out` variable examples](2_examples.md#variables-scope-and-flow-analysis) read each variable only on paths where the call has assigned it. Moving a read to the other path can produce `CS0165`.

```csharp
guard (args.Length > 0 && int.TryParse(args[0], out var port)) else
{
    Console.Error.WriteLine(port); // CS0165
    return;
}
```

If `args` is empty, `&&` skips `TryParse`. The variable `port` is in scope but not definitely assigned when the `else` body reads it.

```csharp
guard (skipValidation || TryValidate(input, out var error)) else return;
Console.WriteLine(error); // CS0165
```

Here `||` can skip `TryValidate` on the successful path. If `skipValidation` is true, execution reaches `WriteLine` without assigning `error`.

### Bypassing a guard

```csharp
if (skip) goto Done;
guard (input is string text) else return;

Done:
    Console.WriteLine(text); // CS0165
```

The jump starts outside the `else` body, so `GUARD002` does not apply. The pattern variable is in scope at `Done`, but the jump skips the match. Ordinary definite assignment must account for both paths to the label.

### Warnings

| Example | Existing warning | Report on |
|---|---|---|
| `guard (false) else return;` followed by `Process();` | `CS0162`: Unreachable code. | `Process` |
| `guard (true) else LogWarning();` | `CS0162`: Unreachable code, in addition to `GUARD001` on `else`. | `LogWarning` |
| `guard (ready) else ;` | `CS0642`: Possible mistaken empty statement, in addition to `GUARD001` on `else`. | `;` |
| `guard (ready) else return;` followed by `Use(text.Length);` where `text` may be null | `CS8602`: Possible null dereference when nullable warnings are enabled. | `text` |

## Parsing and diagnostic recovery

As `guard` is a [contextual keyword](2_examples.md#guard-as-a-contextual-keyword), `guard(condition);` remains an invocation regardless of whitespace before `(`. If no identifier named `guard` is in scope, report `CS0103` on `guard`, not a missing `else`.

```csharp
if (enabled)
    guard(condition);
else
    Initialize();
```

The semicolon ends the invocation, so the `else` belongs to the `if`. Compare a [guard nested in an `if`](2_examples.md#a-guard-inside-an-unbraced-if) with an [`if` nested in a guard](2_examples.md#an-if-as-the-failure-body).

Distinguish a missing `else` body from a written statement that can complete normally:

| Source | Expected result |
|---|---|
| `guard (ready) else` followed by the enclosing block's closing brace | Syntax error: missing embedded statement. Do not report `GUARD001`. |
| `guard (ready) else ;` | `GUARD001`: the empty statement can complete normally. The [ordinary empty-statement warning](#warnings) also applies. |
| `guard (ready) else { }` | `GUARD001`: the empty block can complete normally. |

If a jump target cannot be resolved, report the existing label error without `GUARD002`.

If the selected language version does not support guard statements, report the usual feature-availability diagnostic on `guard` only for the statement form, never for an invocation.
