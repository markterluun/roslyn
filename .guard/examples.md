# C# `guard` examples

These examples illustrate valid uses of the [proposed C# `guard` statement](idea.md). The `else` body can be a single statement or a block. In either form, it cannot fall through or contain any `goto` statement.

Unless otherwise stated, existing C# rules for expression evaluation, short-circuiting, variable scope, definite assignment, nullable flow analysis, and reachability apply.

## Basic syntax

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

## Declaring an `out` variable

When a guard appears directly in a block's statement list, an `out` variable declared in its condition is in scope in the `else` body and the rest of that block. If the guard is the unbraced body of another statement, the variable does not escape that embedded statement. Whether it can be read at a given point depends on definite assignment.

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

If `args` is empty, `&&` skips `TryParse`, so `value` is not definitely assigned in the `else` body. After the guard, the call must have run and succeeded. Both `"true"` and `"false"` pass the guard: it checks whether parsing succeeded, not whether `value` is true.

### Using an `out` variable in the `else` body

```csharp
guard (skipValidation || TryValidate(input, out var error)) else
{
    Console.Error.WriteLine(error);
    return;
}
```

The `else` body runs only if `skipValidation` is false and `TryValidate` returns false. That means `error` is definitely assigned inside the `else` body. It is not definitely assigned after the guard because `||` skips the call when `skipValidation` is true.

### Using an `out` variable within and after the condition

```csharp
guard (int.TryParse(input, out var port) && port is >= 1 and <= 65535) else return;

Connect(port);
```

The right operand of `&&` checks the range of `port` only if parsing succeeds. After the guard, `port` is definitely assigned and has passed the range check.

## Assigning an `out` parameter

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

## Nullable `out` variables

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

## Throwing on failure

The `else` body can throw instead of returning. Here the guard establishes that `text` is non-null for the rest of the method.

```csharp
static int GetLength(string? text)
{
    guard (text is not null) else throw new ArgumentNullException(nameof(text));

    return text.Length;
}
```

## Cleanup with `try`/`finally`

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

| `ready` | Order of calls |
| --- | --- |
| `true` | `Process()`, `Cleanup()`, `Done()` |
| `false` | `Cleanup()` only |

The same principle applies to `using`: if the `return` exits a `using` block, its resource is disposed before control returns to the caller.

## Pattern variables and loop exits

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

## Lambda expressions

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

## Asynchronous conditions and exits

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

## Consecutive guards in an iterator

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

## Retrying with a loop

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

If parsing fails, `continue` ends the current iteration. The loop reads another line and tests it independently. Only a successful parse reaches `return number;`. At end of input the method returns `null`. A [retry using `goto`](diagnostics.md#guard002-goto-in-a-guards-else-body) is not permitted.

## An `else` body without an explicit exit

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

Whether the `else` body can complete normally depends on C# reachability rules, not on expected runtime behavior. Moving this loop into a helper method and calling it from the `else` body would no longer satisfy the rule. Even if the helper is annotated with `[DoesNotReturn]`, that attribute informs nullable flow analysis but does not make the end point of the call unreachable.

## Conditions with overloaded operators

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
| --- | --- | --- |
| `True` | Continues | Continues |
| `False` | Returns | Returns |
| `Null` | Returns | Continues |

Using `operator false` to decide when to enter the `else` body would have the same problem. For `SqlBoolean.Null`, both `operator true` and `operator false` return `false`. The guard enters the `else` body because `operator true` returned `false`, without calling `operator false`.

## Contextual keyword and backward compatibility

Treating `guard` as a contextual keyword would let existing code keep using `guard` as an identifier without escaping it as `@guard`.

```csharp
static void Execute(bool condition, Action<bool> guard)
{
    guard(condition);
    guard (condition) else return;

    Process();
}
```

The first statement invokes the delegate named `guard`. The second is a guard statement. The parser distinguishes them by the `;` or `else` after the closing parenthesis, not by the space before `(`.
