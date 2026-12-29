# The `guard` statement

**Status:** C# language design discussion draft. No champion or language version is assumed.

## Summary

Introduce `guard (condition) else statement` to state a requirement for continuing along the current path. Evaluate the condition as for `if`. On success, continue after the guard. On failure, execute the `else` body. **If the condition is not met, execution must not continue past the `else` body along the guarded path.** It is a compile-time error for that body to complete normally or to contain any `goto` statement.

```csharp
static int ParseOrDefault(string input)
{
    guard (int.TryParse(input, out var value)) else return -1;
    return value;
}
```

The proposed feature combines a positive condition, a flat success path and a compiler-checked failure body. It does not introduce a new kind of variable binding, an implicit return or a runtime assertion.

## Motivation

Consider a shipping rule: an order must be packed and either paid for in advance or payable on delivery. An early return can already express this without nesting the rest of the method:

```csharp
if (!(order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)))
{
    ReportProblem(order);
    return;
}

Ship(order);
```

Negating the whole expression preserves its structure. There is no need to distribute the negation or reverse the logical operators. But the reader still has to inspect the body to establish that it cannot fall through to `Ship`.

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else
{
    ReportProblem(order);
    return;
}

Ship(order);
```

The `guard` makes the intent to stop the current path on failure explicit. The distinction matters when the failure policy changes. Suppose a maintainer makes the return conditional:

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else // Error: possible fall-through.
{
    if (order.CanRetry) return;
    ReportProblem(order);
}
```

The corresponding `if` remains legal. Even definite assignment cannot generally catch such a mistake. In `ParseOrDefault`, `TryParse` assigns `value` on both success and failure. Replacing `return -1;` with a logging call in an ordinary early-exit `if` would allow a failed parse to return `0`. With `guard`, the same change is a compile-time error because the failure body can fall through.

If fall-through after failure becomes intentional, the author can use `if`. That change makes the new policy visible at the start of the statement.

## Detailed design

### Grammar and disambiguation

Add `guard` to the contextual keywords and extend *selection_statement* as follows:

```antlr
selection_statement
    : if_statement
    | switch_statement
    | guard_statement
    ;

guard_statement
    : 'guard' '(' boolean_expression ')' 'else' embedded_statement
    ;
```

A guard can occur wherever a selection statement can occur, including as an embedded statement. The parentheses and `else` are required. The *embedded_statement* is the **failure body**. It can be a single statement or a block. Ordinary restrictions on embedded statements apply: a declaration or labeled statement cannot be the unbraced body. There is no additional terminating semicolon.

At the start of a statement, an unescaped `guard` followed by `(` introduces a guard statement when the token following the matching `)` is `else`. Otherwise the ordinary identifier rules apply. Whitespace and comments do not distinguish the forms. `@guard` is always an identifier.

```csharp
static void Execute(bool ready, Action<bool> guard)
{
    guard(ready);                 // Invoke the delegate.
    guard (ready) else return;    // Test ready; do not invoke the delegate.
    Process();
}
```

The guard header runs from `guard` through the required `else`. That `else` is not available to an enclosing `if`. An `else` following the failure body associates with the nearest eligible `if` as usual.

```csharp
if (a) guard(b); else Work();                 // Invocation; else belongs to if.
if (a) guard (b) else return; else Work();    // Guard; the second else belongs to if.
```

### Execution

Let `C` denote the condition and `F` the failure body. Subject to the additional compile-time rules below, the control flow of `guard (C) else F` is that of:

```csharp
if (C) { } else F
```

This is a semantic correspondence, not a source transformation. In particular, the guard and its failure body retain their own source locations.

1. Each time control reaches the guard, evaluate `C` once as a *boolean_expression*, with the same binding, evaluation order, short-circuiting and dynamic behavior as an `if` condition.
2. If the test produces `true`, transfer control to the end point of the guard without executing `F`.
3. If the test produces `false`, transfer control to `F`.
4. If evaluation of `C`, including its truth test, throws, propagate the exception normally. An exception is not a failed test and does not select `F`.

The guard introduces no loop, switch, function or exception-handling region. It does not supply a jump target. `return`, `throw`, `break`, `continue` and `yield break` retain their ordinary meanings and restrictions. There is no implicit action at the end of `F`.

#### Truth testing is not negation

Use the ordinary implicit conversion to `bool` or, where applicable, `operator true`. Do not bind `!C`, `C == false` or a separate call to `operator false` to select the failure body. Operators used *within* `C`, including user-defined conditional logical operators, are unaffected.

For example, a type may define `operator true` and `operator false` but no `operator !`. Even when all three exist, they need not be complementary:

| `System.Data.SqlTypes.SqlBoolean` value | `guard (value) else return;` | `if (!value) return;` |
| --- | --- | --- |
| `True` | Continues | Continues |
| `False` | Returns | Returns |
| `Null` | Returns | Continues |

For `Null`, both truth operators return `false` and `!value` is again `Null`. The guard enters the failure body because the original test did not produce `true`. There is no new truthiness conversion for `bool?` or numeric types.

### Reachability and normal completion

For ordinary reachability, the failure body is reachable if and only if the guard is reachable and the condition does not have the constant value `true`. The end point of a valid guard is reachable if and only if the guard is reachable and the condition does not have the constant value `false`.

**It is a compile-time error if the end point of the failure body is reachable from its entry.** For this check, assume the failure body is entered, even if the condition is constant `true` or the guard itself is unreachable. Apply ordinary C# reachability rules *within* the body, including the rules for constant expressions. This assumption does not affect ordinary unreachable-code warnings, definite assignment or nullable analysis.

```csharp
guard (true) else LogFailure();  // Error, even though LogFailure cannot run.
guard (true) else return;        // Valid; ordinary warnings still apply.
```

The requirement applies even to the last statement of a `void` method. It is a property of the body, not a requirement to find a particular keyword.

| Failure body, in an otherwise valid context | Result |
| --- | --- |
| `{ }` or `LogFailure();` | Invalid: reaches its end point. |
| `{ if (fatal) throw new Exception(); return; }` | Valid: the exits may differ. |
| `{ while (true) { Work(); } }` | Valid: no reachable exit from the loop. |
| `{ while (true) { if (done) break; } }` | Invalid: the `break` exits only the inner loop. |
| `Fail();` where `Fail` has `[DoesNotReturn]` | Invalid: the attribute informs nullable analysis, not statement reachability. |
| `await LogFailureAsync();` or `yield return item;` | Invalid: execution can resume and reach the end point. |
| `yield break;` | Valid in an iterator: enumeration ends. |

### Scope, definite assignment and nullable flow

Apply the same declaration-space and scope rules as for an `if` in the same position. The guard does not wrap the following statements in a new scope. When a guard appears directly in a block's statement list, an `out` variable or pattern variable introduced by its condition is in scope in the failure body and subsequent statements of that block. A variable declared inside a failure block does not escape it. When the guard is itself the unbraced body of another statement, its condition variables do not escape that embedded statement.

The condition receives the incoming flow state of the guard. The failure body receives the state after a false test. The transfer to the guard's end point receives the state after a true test. There is no normal flow from the failure body to that end point. Transfers to other targets, including labels and loop back edges, participate in the usual joins. In particular, being in scope does not imply being definitely assigned.

```csharp
guard (args.Length > 0 && int.TryParse(args[0], out var port)
       && port is >= 1 and <= 65535) else
{
    // port is in scope, but the call may have been skipped.
    return;
}

Connect(port); // Definitely assigned.
```

The opposite asymmetry occurs with `||`:

```csharp
guard (skipValidation || TryValidate(input, out var error)) else
{
    Console.Error.WriteLine(error); // The call ran.
    return;
}

// error is not definitely assigned here: skipValidation may have been true.
```

An `out` parameter of the enclosing method must still be assigned on every normal return, including one in the failure body. For example, if `port` in the first example were an `out` parameter rather than a new local, the failure body would have to assign it before returning because `args` might be empty.

Nullable flow follows the same branches, including conditional postconditions such as `[NotNullWhen(true)]`. The existing rules for conditional access and definite assignment continue to apply:

```csharp
static int GetNameLength(Dictionary<string, string>? names, string key)
{
    guard (names?.TryGetValue(key, out var name) == true) else return 0;
    return name.Length;
}
```

On success the lookup ran and succeeded. `name` is definitely assigned and known to be non-null. Similarly, `guard (text is not null) else throw new ArgumentNullException(nameof(text));` establishes the non-null state of `text`. A guard does not suppress unrelated nullable warnings or guarantee that subsequently mutated state still satisfies its condition.

### Prohibition of `goto`

**It is a compile-time error for a *goto_statement* to occur anywhere in the failure body of a `guard`.** This includes `goto label;`, `goto case expression;` and `goto default;`.

The fall-through rule alone would allow a failed guard to be bypassed:

```csharp
guard (order.IsPaid) else goto Ship; // Error: goto in a guard's else body.
Ship:
    ShipOrder(order);
```

The end point of `goto Ship;` is unreachable, yet the jump would allow an unpaid order to reach `ShipOrder`. Banning `goto` prevents this abuse without asking the compiler or the reader to trace the jump's destination.

The restriction is syntactic. It applies throughout both single-statement and block bodies, including in unreachable code, local functions and anonymous functions. There are no exceptions for jumps that stay inside the body or jump back to retry. Use a [loop with `continue`](examples.md#retrying-with-a-loop) to retry.

The restriction does not affect `goto` statements outside guard failure bodies. A `break` or `continue` can still leave the current path through its enclosing construct. For example, `continue` skips the rest of the current iteration; it does not resume at the next statement after the guard.

### Interaction with other statements

**Loops and iterators.** A failure may end an iteration, exit a loop, or end enumeration. Consecutive guards test independently and in source order.

```csharp
static IEnumerable<int> ReadNumbers(TextReader reader)
{
    while (true)
    {
        guard (reader.ReadLine() is string line) else yield break;
        guard (int.TryParse(line, out var number)) else continue;
        yield return number;
    }
}
```

`ReadLine()` runs once per iteration. The pattern variable `line` is definitely assigned at the second guard. A failure body could also choose between `break` and `continue` on different paths.

**Functions and cleanup.** A `return` inside a lambda or local function returns from that invocation, not its caller. Leaving a `try` or `using` executes the same cleanup as the corresponding transfer in an `if`. A successful guard inside a `try` continues *inside* that `try`. A guard does not permit an otherwise illegal transfer out of a `finally`.

**Asynchronous execution.** Suspension preserves the point of execution. Resuming an awaited condition does not start the test again.

```csharp
guard (await ValidateAsync(input)) else
{
    await LogFailureAsync(input);
    return;
}
```

If validation faults, the exception propagates without calling `LogFailureAsync`. If validation returns `false`, logging may suspend and resume; the explicit `return` prevents fall-through.

### Diagnostics

`GUARD001` and `GUARD002` are local to this draft, not assigned C# diagnostic numbers. The wording and locations are recommendations for Roslyn.

| ID | Proposed message | Location and frequency |
| --- | --- | --- |
| `GUARD001` | Control cannot fall through the 'else' body of a 'guard' statement. | The `else` keyword only, once per guard. |
| `GUARD002` | A 'goto' statement is not permitted in the 'else' body of a 'guard' statement. | The `goto` keyword only, once per statement, even inside nested guards. |

Report both errors if the body contains a `goto` and its end point is reachable from its entry.

Existing errors and warnings retain their meanings. For example, an unassigned local read is still CS0165, an unassigned `out` parameter on return is CS0177, and a possible null dereference can still produce CS8602. If `guard (false) else return;` makes a following statement unreachable, the usual CS0162 warning applies.

An unresolved label in a failure body produces CS0159 in addition to GUARD002. A missing statement after `else` calls for syntax recovery, not a fall-through error on an invented body. A written `{ }` is different: its end point is reachable.

### Compatibility

Existing calls, declarations and member names using `guard` remain valid. In particular, `guard(condition);` is an invocation even if name lookup fails. A compiler supporting the syntax should report the usual feature-availability diagnostic on `guard` for a guard statement in an older language version, not reinterpret a valid call. An ordinary `if` introduces neither restriction.

The feature requires no new runtime support, library type or metadata encoding. The `goto` ban applies even inside a statement lambda or local function declared in a guard's failure body. The existing rules for expression trees and top-level statements are unchanged. As with other new syntax kinds, tools that enumerate statement kinds exhaustively may require updates.

### Specification changes

The following references use the [C# working draft](https://github.com/dotnet/csharpstandard/tree/draft-v8/standard). Subsequent feature specifications continue to apply.

| Area | Change |
| --- | --- |
| [Keywords (§6.4.4)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/lexical-structure.md#644-keywords) and [selection statements (§13.8)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/statements.md#138-selection-statements) | Add the contextual keyword, grammar, disambiguation and execution rules above. |
| [Boolean expressions (§12.26)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/expressions.md#1226-boolean-expressions) | Add the controlling expression of a guard to the contexts that use a Boolean expression. |
| [Definite assignment for `if` (§9.4.4.6)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/variables.md#9446-if-statements) | Add a parallel rule for guards, using the false state for the body and the true state for normal completion. Preserve [improved definite assignment](https://github.com/dotnet/csharplang/blob/main/proposals/csharp-10.0/improved-definite-assignment.md). |
| [Reachability (§13.2)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/statements.md#132-end-points-and-reachability) | Specify ordinary reachability separately from the fall-through check, which assumes entry to the failure body. |
| [`goto` (§13.10.4)](https://github.com/dotnet/csharpstandard/blob/draft-v8/standard/statements.md#13104-the-goto-statement) | Prohibit all forms of *goto_statement* anywhere in a guard's failure body. |

## Roslyn implementation considerations

These are implementation suggestions, not requirements on a conforming compiler.

- **Parsing and binding:** Preserve a distinct `GuardStatementSyntax` and bound statement. Reuse the Boolean and embedded-statement binders. Keep `else` and its body directly on the guard to avoid assumptions that an `ElseClauseSyntax` always belongs to an `if`.
- **Analysis:** Reject each source `goto` in a failure body during binding, without inspecting its target. Check the body's end point separately before lowering or adding implicit method returns. Report both diagnostics without requiring emit.
- **Analyzer APIs:** One option is `IConditionalOperation` with an implicit empty `WhenTrue` block and the source body as `WhenFalse`. Check assumptions about `IfStatementSyntax` in consumers before choosing this over a dedicated operation.
- **Lowering:** Branch on the bound condition's true result to a fresh label after the failure body. Leave the following statements in place. No synthetic exit, negated expression or extra scope is needed. The branch's sequence point spans `guard` through `)`, excluding `else`. Preserve failure-body sequence points, coverage and Edit and Continue remapping.

Compare valid programs with their positive `if`/`else` equivalents for flow states, observable effects and emitted code. Test fall-through and prohibited `goto` statements independently and together, including in dead code. Verify that incremental parsing distinguishes a call from a guard as the user edits `;` into `else return;` and back.

## Drawbacks

- This adds syntax for a pattern already expressible with `if`. For a simple test such as `if (x is null) return;`, the existing form may be shorter and clearer.
- A contextual keyword requires lookahead and careful recovery while editing. Compiler APIs, analyzers, formatters and debuggers must understand another statement kind.
- The blanket ban rejects even a `goto` that could not bypass the check. In return, the rule is local to the failure body and does not depend on where a label is placed.
- A guard describes control flow, not a persistent invariant. Mutable state can change after a successful test.

## Alternatives

| Alternative | Trade-off |
| --- | --- |
| Keep ordinary early-exit `if` statements | No language cost. Both the positive form with an empty success block and the negated form allow the failure body to fall through. |
| Use an analyzer or refactoring | Useful for enforcing a convention. Without an explicit marker it must infer whether fall-through was intentional, particularly after a `return` has been removed. |
| Use a validation helper or contract | Appropriate for shared checks that throw. A helper cannot directly return from its caller, continue its loop or end its iterator. |
| Require a final `return` or `throw` | Easy to explain but rejects mixed exits, loop transfers and bodies that never complete. |

## Prior art

[Swift's `guard`](https://docs.swift.org/swift-book/documentation/the-swift-programming-language/statements/#Guard-Statement) similarly states a condition for continuing. This proposal uses C# Boolean expressions, patterns, `out` variables, embedded statements and reachability rather than adopting Swift's condition lists, optional bindings or `Never` rules.

Earlier C# discussions include [dotnet/csharplang#138](https://github.com/dotnet/csharplang/discussions/138), [dotnet/csharplang#511](https://github.com/dotnet/csharplang/issues/511), [dotnet/roslyn#8181](https://github.com/dotnet/roslyn/issues/8181) and [dotnet/roslyn#11562](https://github.com/dotnet/roslyn/issues/11562). The positive condition and checked failure body are not new ideas. Modern C# already supports the common `out var` and pattern-variable scope scenarios. The case for this feature rests on making the intent to stop the current path explicit and preventing both fall-through and `goto` from defeating it.

## Open question

Is the positive condition plus a compiler-checked failure body valuable enough to justify a new statement over the existing `if` idiom and analyzer support?
