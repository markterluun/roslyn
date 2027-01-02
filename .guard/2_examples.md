# C# `guard` examples

[Concept](1_concept.md) · **Examples** · [Diagnostics](3_diagnostics.md) · [Lowering](4_lowering.md) · [Implementation plan](5_implementation-plan.md) · [Proposal](6_proposal.md)

These examples illustrate valid uses of the proposed C# `guard` statement. The [syntax](1_concept.md#syntax) requires an `else` body, either a single embedded statement or a block. In either form, it must satisfy the [two rules for the `else` body](1_concept.md#core-semantics). See [failure paths](1_concept.md#failure-paths) for a quick comparison.

Unless otherwise stated, existing C# rules for expression evaluation, short-circuiting, variable scope, definite assignment, nullable flow analysis, and reachability apply.

- [Basic syntax and conditions](#basic-syntax-and-conditions)
- [Variables, scope, and flow analysis](#variables-scope-and-flow-analysis)
- [Control flow and failure handling](#control-flow-and-failure-handling)
- [Lambdas, asynchronous methods, and iterators](#lambdas-asynchronous-methods-and-iterators)
- [Language integration and backward compatibility](#language-integration-and-backward-compatibility)

## Basic syntax and conditions

### Single statement

```csharp
guard (condition) else return;
```

### Block

```csharp
guard (condition) else
{
    Console.Error.WriteLine("The condition was not met.");
    return;
}
```

### Multiple conditions

An order can ship when it is packed and the customer has either paid in advance or chosen to pay on delivery.

```csharp
guard (order.IsPacked && (order.IsPaid || order.IsCashOnDelivery)) else return;

Ship(order);
```

If the order is not packed, `&&` skips both payment checks. If the order is already paid for, `||` skips the cash-on-delivery check.

### A guard inside an unbraced `if`

```csharp
if (requiresAuthentication)
    guard (user.IsAuthenticated) else return;
else
    LogAnonymousAccess();

ProcessRequest();
```

The first `else` belongs to the guard. The second belongs to the outer `if`, so `LogAnonymousAccess()` runs only when authentication is not required. If authentication is required and the user is not authenticated, the guard returns before `ProcessRequest()`. Compare this with [an invocation followed by the outer `else`](3_diagnostics.md#parsing-and-diagnostic-recovery).

### An `if` as the failure body

```csharp
if (requiresAuthentication)
    guard (user.IsAuthenticated) else
        if (ignoreUnauthorizedRequests) return;
        else throw new UnauthorizedAccessException();

ProcessRequest();
```

Here the second `else` belongs to the inner `if`, not the outer one. Both branches of the failure body exit. Removing the `else throw` branch would let the inner `if` [fall through](3_diagnostics.md#only-some-paths-exit). Braces around the inner `if` can make the [association of `else` keywords](6_proposal.md#contextual-keyword-and-else-association) easier to see.

## Variables, scope, and flow analysis

### Declaring an `out` variable

When a guard appears directly in a block's statement list, an `out` variable declared in its condition is in scope in the `else` body and the rest of that block. Whether it can be read at a given point depends on [definite assignment](6_proposal.md#scope-definite-assignment-and-nullable-analysis).

```csharp
static void PrintAnswer(string[] args)
{
    guard (args.Length > 0 && bool.TryParse(args[0], out var value)) else
    {
        Console.Error.WriteLine("Expected 'true' or 'false' as the first argument.");
        return;
    }

    Console.WriteLine(value ? "yes" : "no");
}
```

If `args` is empty, `&&` skips `TryParse`, so [reading `value` in the `else` body](3_diagnostics.md#definite-assignment-on-each-path) would be an error. After the guard, the call must have run and succeeded. Both `"true"` and `"false"` pass the guard: it checks whether parsing succeeded, not whether `value` is true.

### Scope in an unbraced `if`

```csharp
if (validate)
    guard (int.TryParse(input, out var number) && number > 0) else return;

Process(input);
```

Here the guard is the embedded statement of the `if`. The variable `number` is in scope for the range check and the `else` body, but not at `Process(input)`. When `validate` is false, execution skips the guard entirely and proceeds to `Process(input)`. This is different from [bypassing a block-level guard](3_diagnostics.md#bypassing-a-guard), where a variable can be in scope but unassigned.

### Using an `out` variable in the `else` body

```csharp
guard (skipValidation || TryValidate(input, out var error)) else
{
    Console.Error.WriteLine(error);
    return;
}
```

The `else` body runs only if `skipValidation` is false and `TryValidate` returns false. That means `error` is definitely assigned inside the `else` body. It is [not definitely assigned after the guard](3_diagnostics.md#definite-assignment-on-each-path) because `||` skips the call when `skipValidation` is true.

### Using an `out` variable within and after the condition

```csharp
guard (int.TryParse(input, out var port) && port is >= 1 and <= 65535) else return;

Connect(port);
```

The right operand of `&&` checks the range of `port` only if parsing succeeds. After the guard, `port` is definitely assigned and has passed the range check.

### Assigning an `out` parameter

Unlike a local declared with `out var`, an `out` parameter of the enclosing method must be assigned on every path that returns to the caller, including an early return from the `else` body.

```csharp
static bool TryGetPort(string[] args, out int port)
{
    guard (args.Length > 0 && int.TryParse(args[0], out port) && port is >= 1 and <= 65535) else
    {
        port = 0;
        return false;
    }

    return true;
}
```

If `args` is empty, `TryParse` never runs. Assigning `port = 0` in the `else` body covers that path and discards any parsed value outside the accepted range. Zero is the failure sentinel, not a valid port in this example.

### Nullable `out` variables

Definite assignment tells us that a variable has a value, not whether that value is null. With nullable reference types enabled, `[NotNullWhen(true)]` tells the compiler that `name` is non-null when `TryGetName` succeeds.

```csharp
using System.Diagnostics.CodeAnalysis;

static bool TryGetName(string? input, [NotNullWhen(true)] out string? name)
{
    name = input?.Trim();
    return !string.IsNullOrEmpty(name);
}

static void PrintNameLength(string? input)
{
    guard (TryGetName(input, out var name)) else return;

    Console.WriteLine(name.Length);
}
```

Only the successful path reaches `name.Length`, so no additional null check is needed.

### Conditional access and definite assignment

```csharp
static int GetNameLength(Dictionary<string, string>? names, string key)
{
    guard (names?.TryGetValue(key, out var name) == true) else return 0;

    return name.Length;
}
```

If `names` is null, `?.` skips the lookup and the comparison with `true` fails. If the key is missing, `TryGetValue` returns `false`. Only a successful lookup passes the guard, so `names` is non-null and `name` is both definitely assigned and known to be non-null.

### Matching multiple pattern variables

```csharp
guard (request is { Id: > 0, User: { Name: string name } user } &&
       user.Email is string email) else return;

SendConfirmation(name, email);
```

The first pattern captures `user` and `name`. Only if it matches does `&&` evaluate `user.Email`. Both `name` and `email` are definitely assigned and non-null when `SendConfirmation` runs.

## Control flow and failure handling

### Nested guards

```csharp
guard (order.IsPaid) else
{
    guard (order.IsCashOnDelivery) else return;

    AddCollectionInstructions(order);
    return;
}

SendReceipt(order);
```

Each guard must independently prevent fall-through. For an unpaid order, the inner guard returns unless the customer chose cash on delivery. If they did, [the outer `else` body still needs the `return`](3_diagnostics.md#fall-through-in-a-nested-guard) after `AddCollectionInstructions(order)`. Only paid orders reach `SendReceipt(order)`.

### Throwing on failure

The `else` body can throw instead of returning. Here the guard establishes that `text` is non-null for the rest of the method.

```csharp
static int GetLength(string? text)
{
    guard (text is not null) else throw new ArgumentNullException(nameof(text));

    return text.Length;
}
```

### Cleanup with `try`/`finally`

```csharp
static void Execute(bool ready)
{
    try
    {
        guard (ready) else return;

        Process();
    }
    finally
    {
        Cleanup();
    }

    Done();
}
```

The `finally` block runs on both paths. If the guard fails, `Cleanup()` runs before the method returns.

| `ready` | Order of calls                     |
| ------- | ---------------------------------- |
| `true`  | `Process()`, `Cleanup()`, `Done()` |
| `false` | `Cleanup()` only                   |

The same principle applies to `using`: if the `return` exits a `using` block, its resource is disposed before control returns to the caller.

### Pattern variables and loop exits

Inside a loop, a failed guard can end the current iteration or leave the loop entirely. The branches of the `else` body need not use the same exit.

```csharp
static void PrintStrings(object?[] items)
{
    foreach (var item in items)
    {
        guard (item is string text) else
        {
            if (item is null) break;
            continue;
        }

        Console.WriteLine(text);
    }
}
```

A null item ends the loop. Any other non-string item is skipped. Only a successful match reaches `Console.WriteLine`, where the pattern variable `text` is definitely assigned.

The target of `break` matters. Here it exits the `foreach` that contains the guard. A `break` that exits a loop nested *inside* the `else` body would resume execution within that body and would not, by itself, prevent fall-through.

### Retrying with a loop

```csharp
static int? ReadNumber(TextReader reader)
{
    while (reader.ReadLine() is string line)
    {
        guard (int.TryParse(line, out var number)) else continue;
        return number;
    }

    return null;
}
```

If parsing fails, `continue` ends the current iteration. The loop reads another line and tests it independently. Only a successful parse reaches `return number;`. At end of input the method returns `null`.

Using `goto` to [retry at a label before the guard](3_diagnostics.md#retrying-with-a-backward-jump) is not permitted because the jump would leave the `else` body.

### Jumping within the `else` body

```csharp
guard (response.IsSuccessStatusCode) else
{
    switch (response.StatusCode)
    {
        case HttpStatusCode.Unauthorized:
            ClearCachedCredentials();
            goto case HttpStatusCode.Forbidden;
        case HttpStatusCode.Forbidden:
            ShowAccessDenied();
            return;
        default:
            throw new HttpRequestException();
    }
}

Process(response);
```

The `goto case` is allowed because its target is inside the `else` body. A [jump to a section of a `switch` enclosing the guard](3_diagnostics.md#jumping-to-an-enclosing-switch-section) would leave that body. Both access failures reach `return`, and all other failures throw. Only a successful response reaches `Process(response)`.

### An `else` body without an explicit exit

```csharp
guard (args.Length > 0) else
{
    while (true)
    {
        RunInteractiveCommand();
    }
}

RunCommand(args[0]);
```

With no arguments, the program runs commands interactively. The loop condition is always true and there is no `break`, so the end point of the `else` body is unreachable. The guard is valid even though the body contains no explicit exit statement.

### Calling a helper marked `[DoesNotReturn]`

Moving the interactive loop into a helper changes how C# determines reachability, even if the helper never returns at runtime.

```csharp
using System.Diagnostics.CodeAnalysis;

[DoesNotReturn]
static void RunInteractiveSession()
{
    while (true)
    {
        RunInteractiveCommand();
    }
}

guard (args.Length > 0) else
{
    RunInteractiveSession();
    return;
}

RunCommand(args[0]);
```

`[DoesNotReturn]` informs nullable flow analysis, but [the end point of the call remains reachable](3_diagnostics.md#other-ways-to-reach-the-end-point) under C# reachability rules. The explicit `return` prevents the `else` body from falling through.

## Lambdas, asynchronous methods, and iterators

### Lambda expressions

```csharp
static void PrintNumbers(List<string> inputs)
{
    inputs.ForEach(input =>
    {
        guard (int.TryParse(input, out var number)) else return;

        Console.WriteLine(number);
    });

    Console.WriteLine("Done");
}
```

The `return` exits only the current invocation of the lambda, not `PrintNumbers`. When parsing fails, `ForEach` continues with the next element. For `PrintNumbers(["1", "invalid", "3"])`, the output is:

```text
1
3
Done
```

### Asynchronous conditions and exits

In an `async` method, both the condition and the `else` body can use `await`.

```csharp
guard (await ValidateAsync(input)) else
{
    await LogFailureAsync(input);
    return;
}
```

If validation fails, execution can resume after `await LogFailureAsync(input)`. The `return` is still needed because suspension alone does not prevent fall-through.

If evaluating the condition throws an exception, the `else` body does not run. For example, if `await ValidateAsync(input)` throws rather than returning `false`, the exception propagates under the usual C# exception-handling rules and `LogFailureAsync` is not called.

### Consecutive guards in an iterator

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

The first guard calls `ReadLine()` exactly once per iteration. At the end of the input, `yield break` ends the sequence. Otherwise, the second guard uses `line` from the first guard and skips lines that cannot be parsed.

Unlike `yield break`, `yield return` alone would not be a valid `else` body. It suspends execution, and the iterator can resume at the following statement.

## Language integration and backward compatibility

### Conditions with overloaded operators

A `guard` tests its condition the same way as an `if`. The `else` body runs when the condition does not evaluate as true. This is not necessarily the same as testing `!condition`.

```csharp
readonly struct CheckResult(bool passed)
{
    public bool Passed { get; } = passed;

    public static bool operator true(CheckResult result) => result.Passed;
    public static bool operator false(CheckResult result) => !result.Passed;
}
```

Given a `CheckResult result`, the guard can use `operator true` to test it:

```csharp
guard (result) else return;
```

The equivalent control flow in existing C# keeps the condition intact and puts the `return` on the `else` branch:

```csharp
if (result) { } else return;
```

Rewriting the guard as `if (!result) return;` would fail to compile because `CheckResult` does not define `operator !`.

Even when `!` is available, negating the condition can change the behavior. For example, negating `System.Data.SqlTypes.SqlBoolean.Null` produces `Null` again. Neither `value` nor `!value` evaluates as true in that case.

| `SqlBoolean` value | `guard (value) else return;` | `if (!value) return;` |
| ------------------ | ---------------------------- | --------------------- |
| `True`             | Continues                    | Continues             |
| `False`            | Returns                      | Returns               |
| `Null`             | Returns                      | Continues             |

Using `operator false` to decide when to enter the `else` body would have the same problem. For `SqlBoolean.Null`, both `operator true` and `operator false` return `false`. The guard enters the `else` body because `operator true` returned `false`, without calling `operator false`.

### `guard` as a contextual keyword

Treating `guard` as a contextual keyword would let existing code keep using `guard` as an identifier without escaping it as `@guard`.

```csharp
static void Execute(bool condition, Action<bool> guard)
{
    guard(condition);
    guard (condition) else return;

    Process();
}
```

The first statement invokes the delegate named `guard`. The second is a guard statement. The [parser distinguishes them](3_diagnostics.md#parsing-and-diagnostic-recovery) by the `;` or `else` after the closing parenthesis, not by the space before `(`.
