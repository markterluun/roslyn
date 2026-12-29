# C# `guard` statement

## Introduction

The [proposed C# `guard` statement](proposal.md) expresses a condition that must hold for execution to continue. If the condition is false, execution enters the `else` body. That body cannot fall through or contain a `goto` statement.

The aim is to make the expected conditions and early exits clear up front, so the main body can focus on the expected case.

Swift introduced `guard` in Swift 2.0, and in my experience it is a valuable complement to `if` statements. The proposal adapts that idea to C# Boolean expressions and embedded statements.

## Motivation

- `guard` expresses intent: "These conditions must hold; otherwise, do not proceed along this path."
- Expressing the happy path through negated conditions can require additional mental effort.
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

A `guard` would express that intent directly: processing requires a nonempty batch. The failure block could log a warning before returning, but the compiler would reject a block that only logs a warning because it could fall through.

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

The `guard` tells us which orders skip the failure block. The remaining `if` determines which of those orders need collection instructions. We can read the failure block to see *how* it handles failure without having to establish *whether* it can fall through.

## Core semantics

**If the condition is not met, execution must not continue past the `else` body along the guarded path.**

- Each time execution reaches a `guard`, it evaluates the condition once.
- If the condition is true, execution skips the `else` body and continues after the guard.
- If the condition is false, execution enters the `else` body.
- The compiler rejects an `else` body that can complete normally or that contains any `goto` statement.

Both checks matter. A `goto` can jump directly to the code after a guard without falling through. That would defeat the guard even though the end point of the `else` body is unreachable. Rather than deciding which targets are safe, the proposal [forbids `goto` throughout the failure body](proposal.md#prohibition-of-goto).

The fall-through check still applies even when the body contains a `return`:

```csharp
guard (!batch.IsEmpty) else
{
    if (stopOnEmpty) return;
    LogWarning();
}
```

When `stopOnEmpty` is false, execution can reach the end of the block after logging the warning. A `return` on one path is not enough.
