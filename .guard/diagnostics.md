# Diagnostics for the C# `guard` statement

This document describes compiler diagnostics for the [proposed C# `guard` statement](idea.md). The [valid examples](examples.md) should compile without guard-specific diagnostics.

`GUARD001` and `GUARD002` are reference IDs used in this proposal, not assigned C# diagnostic numbers. Existing C# compiler diagnostics retain their `CS` IDs.

The starting point is the ordinary C# control flow of `if (condition) { } else ...`. A `guard` adds two independent requirements: the `else` body cannot complete normally and it cannot contain any `goto` statement.

Both requirements apply even when the condition is always true or the guard itself is unreachable. Check for fall-through **as if the `else` body were entered**, using ordinary C# reachability within the body. The `goto` ban does not depend on reachability.

## GUARD001: The `else` body can fall through

> Control cannot fall through the 'else' body of a 'guard' statement.

**Report on:** the `else` keyword only, once per guard. Do not mark the closing brace.

```csharp
guard (!batch.IsEmpty) else // GUARD001
{
    if (stopOnEmpty) return;
    LogWarning();
}

Process(batch);
```

When `stopOnEmpty` is false, execution can reach `Process(batch)` after logging the warning. Finding a `return` on one path is not enough. Prevent fall-through on every path or, if fall-through is intentional, use an ordinary `if`.

The compiler checks whether the **end point of the `else` body is reachable from its entry**. This is similar to checking a `switch` section for fall-through (CS0163 and CS8070). It is not a search for particular statements.

```csharp
guard (true) else LogWarning(); // GUARD001: LogWarning() can complete normally.
guard (true) else return;       // Valid: return cannot fall through.
```

Under ordinary C# reachability, both failure bodies are unreachable. For GUARD001, assume each body is entered. `LogWarning();` can then reach its end point, but `return;` cannot.

| `else` body | Expected result | Reason |
| --- | --- | --- |
| `LogWarning();` or `{ }` | GUARD001 | Execution can reach the end of the body. |
| `{ if (fatal) throw new InvalidOperationException(); }` | GUARD001 | The nonfatal path falls through. |
| `{ if (fatal) throw new InvalidOperationException(); return; }` | Valid | The two paths may exit differently. |
| `{ while (true) { Work(); } }` | Valid | The loop has no reachable `break`. |
| `{ while (true) { if (done) break; } }` | GUARD001 | The `break` exits the inner loop, not the `else` body. |
| `Fail();` where `Fail` is annotated with `[DoesNotReturn]` | GUARD001 | Nullable flow analysis uses the attribute, but C# reachability does not. |
| `await LogFailureAsync();` | GUARD001 | Execution can resume after the `await`. |
| `yield return item;` | GUARD001 | Enumeration can resume after yielding the item. |
| `yield break;` | Valid | Enumeration ends. |

The examples assume an appropriate enclosing context. Even when the guard is the last statement of a `void` method, an empty `else` body should be an error. The check concerns the end point of the body, not whether another statement happens to follow it.

## GUARD002: `goto` in a guard's `else` body

> A 'goto' statement is not permitted in the 'else' body of a 'guard' statement.

**Report on:** the `goto` keyword only, once per statement, even when guard bodies are nested.

```csharp
guard (order.IsPaid) else goto Ship; // GUARD002
Ship:
    ShipOrder(order);
```

An unpaid order must not reach `ShipOrder` through the failure body. The `goto` cannot fall through, so GUARD001 alone would miss this bypass. Report GUARD002 even if the target is a retry label or a label inside the body.

| Source in the `else` body | Expected result |
| --- | --- |
| `goto Retry;` | GUARD002, even if the retry would test the condition again. Use a [loop with `continue`](examples.md#retrying-with-a-loop) instead. |
| `{ goto Stop; Stop: return; }` | GUARD002, even though the target is inside the body. |
| `{ if (false) goto Done; return; }` | GUARD002, even though the jump is unreachable. |
| `goto case 1;` or `goto default;` | GUARD002, even in an otherwise valid `switch` context. |

The ban covers every source `goto` in the body, including inside local functions and anonymous functions. The target is irrelevant to GUARD002. A `goto` outside all guard failure bodies is subject only to the usual C# rules.

The checks are independent. In this example, report both errors:

```csharp
guard (ready) else // GUARD001
{
    goto Log; // GUARD002
Log:
    LogFailure();
}

Process();
```

The jump is prohibited, and `LogFailure()` can complete normally, making the end point of the `else` body reachable.

## Existing C# diagnostics

Use the same rules and source locations as for the corresponding `if` statement. In particular, test the condition directly rather than synthesizing `!condition`: its type can define `operator true` without defining `operator !`.

| Situation | Existing diagnostic | Report on |
| --- | --- | --- |
| `guard (42) else return;` | CS0029: cannot implicitly convert `int` to `bool` | `42` |
| `guard (flag) else return;` where `flag` is `bool?` | CS0266: no implicit conversion from `bool?` to `bool` | `flag` |
| A short-circuited `out` declaration leaves a local unassigned | CS0165: use of unassigned local variable | The read of the variable |
| An early return leaves an `out` parameter unassigned | CS0177: `out` parameter must be assigned | The return statement |
| `guard (ok) else goto Missing;` with no such label in scope | CS0159: no such label in scope, in addition to GUARD002 on `goto` | `Missing` |
| `guard (ok) else continue;` outside a loop | CS0139: no enclosing loop | `continue;` |
| A `return` leaves a `finally` body | CS0157: control cannot leave a `finally` clause | `return` |
| `guard (ok) else return;` in a method returning `int` | CS0126: a return value is required | `return` |
| An ordinary `return` in an iterator | CS1622: use an iterator exit instead | `return` |

For example, the following guard has a valid exit but an invalid read:

```csharp
guard (args.Length > 0 && int.TryParse(args[0], out var port)) else
{
    Console.Error.WriteLine(port); // CS0165
    return;
}
```

When `args` is empty, `TryParse` never runs. `port` is in scope but not definitely assigned. With `||`, the skipped call can instead affect the continuing path:

```csharp
guard (skipValidation || TryValidate(input, out var error)) else return;
Console.WriteLine(error); // CS0165
```

Keep ordinary warnings distinct from guard errors. For example, a successful guard that says nothing about a nullable reference does not suppress CS8602 on a later dereference. If `guard (false) else return;` makes the following statement unreachable, the usual CS0162 warning applies there.

## Parsing and diagnostic recovery

- `guard(condition);` is a method or delegate invocation. If `guard` is not in scope, report the usual name lookup error (CS0103), not a missing `else`. Whitespace before `(` makes no difference.
- In `if (enabled) guard(condition); else Initialize();`, the semicolon ends the invocation. The `else` belongs to the `if`.
- For `guard (condition) else` followed by a closing brace, report a missing embedded statement, not GUARD001. A written `else { }`, by contrast, is syntactically complete and triggers GUARD001.
- When the feature is unavailable in the selected language version, report the ordinary feature-availability diagnostic on `guard` only for the statement form.
