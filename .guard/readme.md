# The proposed C# `guard` statement

Inspired by Swift, `guard` states what must be true for execution to continue. If the condition succeeds, execution skips the `else` body. If it fails, the body runs and **must not let execution continue along the guarded path**.

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else return;

Ship(order);
```

## Why `guard`?

An `if` tells us when its body runs. We have to inspect the body to see whether any path can fall through.

The compiler rejects a `guard` whose `else` body can fall through. In the shipping example, replacing `return;` with `LogFailure(order);` would be a compile-time error because logging alone would let execution fall through to `Ship(order)`.

Fall-through is only part of the problem. A `goto` could jump straight to `Ship(order)` even when the order fails the check. To prevent that bypass, the compiler forbids **every `goto` statement** anywhere in a guard's `else` body, regardless of its target.

In a loop, a failed guard can skip the current item instead of returning from the method:

```csharp
foreach (var line in lines)
{
    guard (int.TryParse(line, out var number)) else continue;
    Process(number);
}
```

## Index

1. [Idea](idea.md) - Motivation and core semantics.
2. [Examples](examples.md) - Everyday uses and interactions with existing C# features.
3. [Diagnostics](diagnostics.md) - Which failure bodies the compiler should reject and why.
4. [Lowering](lowering.md) - How Roslyn could translate a guard into ordinary control flow.
5. [Implementation plan](implementation-plan.md) - Compiler and editor changes, dependencies and tests.
6. [Proposal](proposal.md) - Formal language design, trade-offs and alternatives.
