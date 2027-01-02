# C# `guard` statement

**Concept** · [Examples](2_examples.md) · [Diagnostics](3_diagnostics.md) · [Lowering](4_lowering.md) · [Implementation plan](5_implementation-plan.md) · [Proposal](6_proposal.md)

## Introduction

The proposed C# `guard` statement expresses a condition that must hold for execution to continue along the current path. It tests the condition just as an `if` does. If the condition does not evaluate as true, execution enters the `else` body. That body [cannot fall through or jump out by `goto`](#core-semantics).

```csharp
guard (!batch.IsEmpty) else return;

Process(batch);
```

The aim is to make the expected conditions and early exits clear up front, so the main body can focus on the expected case.

Swift introduced `guard` in Swift 2.0, and in my experience it is a valuable complement to `if` statements. The proposal adapts that idea to C# Boolean expressions and embedded statements.

## Motivation

- `guard` expresses intent: "These conditions must hold; otherwise, do not proceed along this path."
- Expressing the happy path through negated `if` conditions can require additional mental effort.
- An `if` block requires inspection to see which paths can fall through, especially when conditions are nested.

### Intent

With `if`, the condition tells us when to do something. With `guard`, it tells us what must be true to continue. The intent to stop the current path on failure is part of the statement itself.

Consider two ways to handle an empty batch:

```csharp
if (batch.IsEmpty) LogWarning();
```

```csharp
if (batch.IsEmpty) return;
```

Both `if` statements express the same condition. In the first case, an empty batch warrants a warning. In the second, it is a reason to stop processing. Only the `return` tells us that processing must not continue with an empty batch.

A `guard` would express that intent directly: processing requires a nonempty batch. The `else` body could log a warning before returning, but the compiler would reject a body that only logs a warning because it could fall through.

### Human readability

Suppose both conditions must be met to continue. Using `if` for an early return means expressing the opposite of this happy path:

```csharp
if (!condition1IsMet || !condition2IsMet) return;
```

To work out when execution continues, the reader has to reverse the logic: "either condition is **not** met" becomes "**both** conditions are met." A `guard` could state the happy path directly:

```csharp
guard (condition1IsMet && condition2IsMet) else return;
```

The difference is easier to see when a rule mixes `&&` and `||`. Suppose an order can ship when it is packed and the customer has either paid in advance or chosen to pay on delivery.

```csharp
if (!order.IsPacked || (!order.IsPaid && !order.IsCashOnDelivery)) return;
```

Here, negating each part of the rule also reverses the operators. The `and` linking the two requirements becomes `||`, and the `or` between the payment options becomes `&&`.

We could preserve the grouping and operators by negating the entire expression instead:

```csharp
if (!(order.IsPacked && (order.IsPaid || order.IsCashOnDelivery))) return;
```

The inner expression now reads like the shipping rule, but the leading `!` still asks us to read it as a reason to stop. With `guard`, the condition answers the question directly: when can the order ship?

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else return;
```

### Why `if` blocks require inspection

When we read `if (!order.IsPaid)`, we know when the block runs. We don't yet know whether an unpaid order can reach `Ship(order)`. With a single `return` on the same line, the answer is apparent at a glance. In a longer block, even finding a `return` may not answer the question.

```csharp
if (!order.IsPaid)
{
    if (order.IsCashOnDelivery)
    {
        AddCollectionInstructions(order);
    }
    else
    {
        RequestPayment(order);
        return;
    }
}

Ship(order);
```

Here, one branch exits and the other continues. To see which unpaid orders can ship, we have to trace both branches and relate the nested condition back to the outer one. Each additional nested `if` can introduce another path to check.

With `guard`, we can separate the payment check from the work needed for orders that pass it. Saving `IsPaid` in a local keeps the single property read of the original example:

```csharp
var isPaid = order.IsPaid;
guard (isPaid || order.IsCashOnDelivery) else
{
    RequestPayment(order);
    return;
}

if (!isPaid)
{
    AddCollectionInstructions(order);
}

Ship(order);
```

The `guard` tells us which orders skip the `else` body. The remaining `if` determines which of those orders need collection instructions. We can read the `else` body to see *how* it handles failure without having to establish *whether* it can fall through.

## Syntax

```text
guard_statement
    : 'guard' '(' boolean_expression ')' 'else' embedded_statement
    ;
```

The [proposed grammar](6_proposal.md#grammar) makes `guard` a selection statement. The required `else` introduces the *failure body*, which can be a [single embedded statement or a block](2_examples.md#basic-syntax-and-conditions). A guard can itself be an embedded statement, for example [inside an unbraced `if`](2_examples.md#a-guard-inside-an-unbraced-if).

In statement position, an unescaped `guard` followed by `(` introduces a guard only when the next token after the matching `)` is `else`. Whitespace and comments do not affect this choice. [`guard(condition);` remains an invocation](2_examples.md#guard-as-a-contextual-keyword).

## Core semantics

**If the condition is not met, execution must not continue past the `else` body along the guarded path.**

- Each time execution reaches a `guard`, it evaluates the condition once.
- If the condition evaluates as true, execution skips the `else` body and continues after the guard.
- If evaluation completes but the condition does not evaluate as true, execution enters the `else` body.
- If evaluating the condition throws, the exception propagates under the usual C# rules without entering the `else` body.

The control flow is that of `if (condition) { } else ...`. The compiler tests the condition directly rather than negating it, which matters for [overloaded operators](2_examples.md#conditions-with-overloaded-operators).

[Variable scope, definite assignment, and nullable flow analysis](2_examples.md#variables-scope-and-flow-analysis) follow the rules of the corresponding `if` statement. Only success reaches the guard's own end point. Other paths can still [bypass the guard](3_diagnostics.md#bypassing-a-guard) or [leave an enclosing loop](2_examples.md#pattern-variables-and-loop-exits) and reach later code.

The compiler enforces two [compile-time restrictions](6_proposal.md#compile-time-restrictions), even when the condition is always true or the guard itself is unreachable:

- [No fall-through](3_diagnostics.md#guard001-the-else-body-can-complete-normally): assuming execution enters the `else` body, its end point must be unreachable under the standard C# reachability rules. This applies even if the guard is the last statement in a method.
- [No outward `goto`](3_diagnostics.md#guard002-a-goto-leaves-the-else-body): a `goto`, `goto case`, or `goto default` must not leave any guard `else` body containing the jump, even if the jump is unreachable. This check stops at [local function and lambda boundaries](3_diagnostics.md#nested-bodies-and-unreachable-jumps).

### Failure paths

The following tables assume an appropriate enclosing context. The first shows complete failure bodies. The second describes which jumps may appear *within* a body.

| Failure body | Prevents fall-through? |
|---|---|
| `return` | Yes |
| `throw` | Yes |
| `break` out of a loop or `switch` enclosing the guard | Yes |
| `continue` to the next iteration of a loop enclosing the guard | Yes |
| `yield break` | Yes |
| `while (true)` with no reachable `break` targeting the loop | Yes |
| `yield return` alone | No |
| An `await` expression statement alone | No |
| A [call to a method marked `[DoesNotReturn]`](2_examples.md#calling-a-helper-marked-doesnotreturn) alone | No |
| An empty statement (`;`) or block (`{ }`) | No |

| Jump in the failure body | Allowed target? |
|---|---|
| `goto` to a label within the same failure body | Yes |
| `goto case` or `goto default` within a `switch` nested in the failure body | Yes |
| `goto case` or `goto default` targeting a `switch` enclosing the guard | No |
| `goto` to a label after the guard | No |
| `goto` to a retry label before the guard | No |

An [internal jump can still allow fall-through](3_diagnostics.md#an-internal-jump-that-still-allows-fall-through). For nested guards, the target must remain inside [every failure body containing the jump](3_diagnostics.md#nested-bodies-and-unreachable-jumps) in the same function.

### Why both checks are needed

The fall-through check still applies even when the `else` body contains a `return`:

```csharp
guard (!batch.IsEmpty) else
{
    if (stopOnEmpty) return;
    LogWarning();
}
```

When `stopOnEmpty` is false, execution can reach the end of the block after logging the warning. A `return` on one path is not enough.

The restriction on jumps matters because a `goto` can bypass the end of the `else` body without falling through:

```csharp
guard (order.IsPaid) else goto ShipOrder; // Error: the target is outside the else body.

ShipOrder:
    Ship(order);
```

Here, an unpaid order would still reach `Ship(order)`. The rule also excludes jumps to labels before the guard, even if the jump would cause the condition to be evaluated again.

By contrast, a jump within the `else` body is allowed:

```csharp
guard (order.IsPaid) else
{
    if (order.IsCancelled) goto Failure;
    RequestPayment(order);

Failure:
    return;
}

Ship(order);
```

Both failure paths reach `return` without leaving the block by `goto`. Only paid orders reach `Ship(order)`.
