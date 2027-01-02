# C# language proposal: The `guard` statement

[Concept](1_concept.md) · [Examples](2_examples.md) · [Diagnostics](3_diagnostics.md) · [Lowering](4_lowering.md) · [Implementation plan](5_implementation-plan.md) · **Proposal**

**Status:** Draft for discussion. No C# language version has been assigned.

## Summary

Introduce a `guard` statement that specifies the condition required to continue along the current path. If the condition does not test true, execution enters a required `else` body. The compiler enforces [two restrictions](#compile-time-restrictions): the body cannot complete normally, and a `goto` cannot leave it.

```csharp
static int ParseOrDefault(string input)
{
    guard (int.TryParse(input, out var value)) else return -1;
    return value;
}
```

The condition states what must succeed. The `else` body states what to do on failure. Only a successful parse reaches `return value;` in this method.

**Detailed design:** [Grammar](#grammar) · [Parsing](#contextual-keyword-and-else-association) · [Execution](#execution) · [Restrictions](#compile-time-restrictions) · [Reachability](#reachability-and-transfers-of-control) · [Variable scope and flow](#scope-definite-assignment-and-nullable-analysis)

## Motivation

An early exit written with `if` often expresses the opposite of the requirement. For example, an order may ship when it is packed and the customer has either paid or chosen to pay on delivery:

```csharp
if (!order.IsPacked || (!order.IsPaid && !order.IsCashOnDelivery))
{
    RequestReview(order);
    return;
}

Ship(order);
```

The reader must reconstruct the shipping rule and inspect the body to determine whether an order that fails the check can still ship. Removing the `return` changes that behavior without making the `if` statement invalid.

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else
{
    RequestReview(order);
    return;
}

Ship(order);
```

The guard expresses the shipping rule directly. Removing the `return` is now a compile-time error. This distinction matters most when the failure body has several branches: the compiler checks all paths, not merely the presence of an exit statement.

The proposal adapts Swift's `guard` statement to C# Boolean expressions, embedded statements, and control flow. It does not introduce a new form of variable declaration or an implicit action on failure.

## Detailed design

### Grammar

Add `guard_statement` as an alternative to `selection_statement`, making it available wherever an `embedded_statement` is permitted.

```text
selection_statement
    : if_statement
    | switch_statement
    | guard_statement
    ;

guard_statement
    : 'guard' '(' boolean_expression ')' 'else' embedded_statement
    ;
```

The *condition* is the `boolean_expression`. The *failure body* is the `embedded_statement` following `else`. Both the `else` keyword and the failure body are required. The body can be a block or any other embedded statement that satisfies the rules below.

### Contextual keyword and `else` association

In statement position, the unescaped identifier `guard` is a contextual keyword when the next token is `(` and the token following the matching `)` is `else`. Otherwise, `guard` retains its ordinary meaning as an identifier. This decision depends on tokens, not whitespace, comments, or name lookup. `@guard` is always an identifier.

```csharp
if (enabled)
    guard(ready);
else
    Initialize();
```

Here the semicolon ends an invocation. The `else` belongs to the `if`. In contrast:

```csharp
if (enabled)
    guard (ready) else return;
else
    Initialize();
```

The first `else` is required by the guard. The second belongs to the outer `if` because `return;` completes the guard's syntax. If the [failure body is itself an `if`](2_examples.md#an-if-as-the-failure-body), the ordinary nearest-`if` rule applies to a subsequent `else`.

### Execution

For a guard with condition `E` and failure body `S`, the condition is bound and evaluated as the condition of an `if` statement in the same context. Subject to the [additional compile-time rules](#compile-time-restrictions), its execution is equivalent to:

```text
if (E) { } else S
```

Each time control reaches the guard, `E` is evaluated once, with the usual evaluation order and short-circuiting behavior.

1. If the Boolean test yields `true`, control transfers to the end point of the guard without executing `S`.
2. If the Boolean test yields `false`, control transfers to the beginning of `S`.
3. If evaluation of `E` or its Boolean test throws, the exception propagates under the usual exception-handling rules. Control does not enter `S`.

This equivalence preserves implicit conversions, user-defined truth operators, and dynamic binding. It does **not** mean `if (!E) S`. A type may [support `operator true` without supporting `operator !`](2_examples.md#conditions-with-overloaded-operators). For `System.Data.SqlTypes.SqlBoolean.Null`, neither the value nor its negation tests true. A guard enters the failure body in that case; an `if` testing the negation would skip it. Testing `operator false` separately would also give the wrong result.

### Compile-time restrictions

The following two restrictions apply independently to each guard, even when the guard is unreachable or its condition is the constant `true`. See [failure paths and jump targets](1_concept.md#failure-paths) for a comparison.

#### The failure body cannot complete normally

It is a compile-time error if the end point of the failure body is reachable **assuming that the beginning of that body is reachable**. Apply the ordinary C# [end point and reachability rules](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/statements#132-end-points-and-reachability) within the body. The assumption changes only the entry state for this check.

```csharp
guard (true) else LogFailure();          // Error: the call can complete normally.
guard (true) else return;                // Valid, subject to ordinary warnings.
guard (ready) else { if (stop) return; } // Error: stop can be false.
```

An implicit return at the end of the enclosing method is not part of the failure body. A call to a method marked `[DoesNotReturn]` does not by itself satisfy this rule: the attribute informs nullable flow analysis, not end point reachability. Conversely, `while (true) { }` satisfies the rule without an explicit exit statement.

For [nested guards](3_diagnostics.md#fall-through-in-a-nested-guard), assume entry to each failure body only when checking that body. When checking the outer body, analyze the inner guard normally, including its success path only if reachable.

#### A `goto` cannot leave a failure body

For each `goto`, `goto case`, or `goto default` statement, its resolved target must be within **every** guard failure body that contains the statement in the same function. It is a compile-time error to violate this restriction, even if the jump is unreachable. A local function or anonymous function starts a separate context for this rule.

```csharp
guard (order.IsPaid) else goto ShipOrder; // Error: target outside the body.

ShipOrder:
    Ship(order);
```

The jump makes the failure body's end point unreachable, but it would still allow an unpaid order to ship. This is why the first restriction alone is insufficient. The direction of the jump is immaterial: a jump to a retry label before the guard is also prohibited.

```csharp
guard (order.IsPaid) else
{
    if (order.IsCancelled) goto Failure;
    RequestPayment(order);

Failure:
    return;
}
```

Here the target is inside the failure body and both paths return. Similarly, a jump between sections of a `switch` inside the body is permitted; a jump to a section of a `switch` enclosing the guard is not. An internal jump does not exempt the body from the end point check.

### Reachability and transfers of control

For ordinary reachability, a guard behaves as the corresponding `if` statement:

- The beginning of the failure body is reachable if and only if the guard is reachable and its condition is not the constant `true`.
- The end point of a valid guard is reachable if and only if the guard is reachable and its condition is not the constant `false`.

The [assumed entry](#the-failure-body-cannot-complete-normally) used to check the failure body does not affect [unreachable-code warnings](3_diagnostics.md#warnings), definite assignment, or nullable analysis.

The guard introduces no new target for `break`, `continue`, `return`, or `yield break`. Existing restrictions on those statements and on `throw` continue to apply. Different paths through a failure body may use different exits.

```csharp
foreach (var item in items)
{
    guard (item is string text) else
    {
        if (item is null) break;
        continue;
    }

    Console.WriteLine(text);
}
```

The `break` exits the enclosing loop. The `continue` starts its next iteration. Neither reaches the guard's end point. A `break` that exits a loop *inside* the failure body, however, can leave the end point of that body reachable.

Transfers of control retain their ordinary cleanup behavior, including execution of `finally` blocks and disposal of `using` resources. A `return` in a lambda returns from that invocation of the lambda. In an asynchronous method or iterator, `await` and `yield return` can suspend execution and subsequently resume; neither alone prevents fall-through. `yield break` terminates iteration.

### Scope, definite assignment, and nullable analysis

The scope and declaration space of each variable, its definite-assignment state, and its nullable flow state are determined as for `if (E) { } else S` in the same context.

- A pattern variable or `out` variable declared in a guard condition directly in a block's statement list is in scope in the failure body and subsequent statements in that block. If the guard itself is an embedded statement of an `if`, its condition variables do not extend beyond that embedded statement.
- A declaration in the failure body retains its ordinary scope. The guard does not promote it to the enclosing block.
- The failure body receives the state of the condition when false. At the end point of a valid guard, only the state when true contributes. Transfers to other destinations contribute their states at those destinations.

```csharp
static int GetPort(string[] args)
{
    guard (args.Length > 0 && int.TryParse(args[0], out var port)) else
    {
        // Reading port here would be an error: TryParse might not have run.
        return 0;
    }

    return port;
}
```

The same rules preserve null-state information established by patterns and [attributes such as `NotNullWhen(true)`](2_examples.md#nullable-out-variables). An [`out` parameter of the enclosing method](2_examples.md#assigning-an-out-parameter) must still be assigned on every normal return, including a return from the failure body.

The guarantee concerns the guard's own end point, not every later statement. An unrelated branch can [bypass the guard](3_diagnostics.md#bypassing-a-guard). A label following it must account for all incoming paths.

## Diagnostics

The following identifiers are provisional, not assigned C# error numbers.

| ID | Compile-time error | Proposed location |
| --- | --- | --- |
| [`GUARD001`](3_diagnostics.md#guard001-the-else-body-can-complete-normally) | The `else` body of a `guard` statement cannot complete normally. | Once on the `else` keyword |
| [`GUARD002`](3_diagnostics.md#guard002-a-goto-leaves-the-else-body) | A `goto` statement cannot transfer control outside the `else` body of a `guard` statement. | Once on the offending `goto` keyword |

Report [both errors](3_diagnostics.md#when-both-checks-fail) if one path jumps out and another falls through. A single jump leaving multiple nested failure bodies receives only one `GUARD002`. If the target cannot be resolved, report the ordinary target diagnostic without `GUARD002`.

A [missing failure body](3_diagnostics.md#parsing-and-diagnostic-recovery) is a syntax error; do not also report `GUARD001` for the missing statement. A written `;` or `{ }` is a present body that can complete normally. Existing diagnostics, including warnings for unreachable code and possible mistaken empty statements, continue to apply.

## Compatibility

Existing declarations and invocations using `guard` as an identifier retain their meaning. In particular, `guard(condition);` is not a guard with a missing `else`. In a language version that does not support the feature, the statement form receives a feature-availability diagnostic on `guard`; an invocation does not.

No runtime, framework, or metadata changes are required.

## Drawbacks

The feature adds syntax for control flow that C# can already express. Readers must learn that the written body runs on failure, and tooling must distinguish an incomplete guard from an invocation while the user is typing. The rule against outward jumps also excludes some intentional retry patterns that are legal with `if`.

## Alternatives

- **Keep using `if`.** A negated condition with an early exit is concise for simple Boolean tests. A positive `if` with an empty successful branch also preserves the exact Boolean test. Neither form requires the failure path to stop.
- **Require a particular exit statement.** Requiring a final `return` or `throw` would reject valid combinations of loop exits and bodies that never finish. Reachability expresses the requirement without prescribing how failure is handled.
- **Use reachability alone or prohibit all `goto` statements.** The former permits jumps directly to guarded work; the latter rejects internal jumps that cannot bypass the guard. Checking the target distinguishes these cases. A [loop with `continue`](2_examples.md#retrying-with-a-loop) supports retries without an outward jump.

## Implementation considerations

These considerations are non-normative. Roslyn can retain a distinct guard node through binding and flow analysis, diagnose invalid bodies without requiring emission, then [branch over the failure body on success](4_lowering.md#local-rewriting). No synthetic exit or additional source scope is necessary. The [running example](5_implementation-plan.md#running-example) connects `ParseOrDefault` to its [illustrative IL](4_lowering.md#example-il).

The proposed [operation tree](4_lowering.md#operation-tree-and-analyzer-support) uses `IConditionalOperation` with an implicit empty true arm and the source failure body as the false arm. The operation retains the guard syntax. The [implementation plan](5_implementation-plan.md#delivery-order) covers parser compatibility, semantic APIs, code generation, debugging, and editor integration.

## Open questions

- Should the feature initially be available under `LanguageVersion.Preview`, as proposed in the [binding plan](5_implementation-plan.md#phase-2-bind-the-guard-and-preserve-variable-scopes)?
- Can existing analyzer consumers safely handle a statement-form `IConditionalOperation` whose syntax is not `IfStatementSyntax`, or is a dedicated operation interface needed?
