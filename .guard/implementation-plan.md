# Implementation plan for the C# `guard` statement

Implement `guard` as a distinct C# statement through binding and flow analysis. A failed guard must not let execution continue along the guarded path. Reject both fall-through and every `goto` in the `else` body before lowering, then use Roslyn's existing conditional branches. No runtime changes are required.

Use the [core semantics](idea.md#core-semantics), [examples](examples.md), [diagnostics](diagnostics.md) and [lowering design](lowering.md) as the acceptance criteria. For valid programs, compare behavior with `if (condition) { } else ...`. Test the two guard-specific restrictions separately.

## Delivery order

Develop the compiler changes together on the feature branch. The steps below are review boundaries, not independently releasable versions of the language. Add tests with each step. Do not enable the feature for users while valid statements can reach an unimplemented compiler pass or invalid statements can be emitted.

| Step | Depends on | Deliverable |
| --- | --- | --- |
| 1. Syntax and compatibility | None | A stable syntax tree that preserves existing uses of `guard` |
| 2. Binding and scope | 1 | A bound guard and a diagnostic for each `goto` in its failure body |
| 3. Flow and diagnostics | 2 | Correct branch states, fall-through detection and both diagnostics without emit |
| 4. Semantic APIs | 2; verify against 3 | Source-level operations, control flow and symbol queries |
| 5. Lowering and debugging | 2; requires 3 before emit | Executable code, sequence points and coverage |
| 6. Editor integration | 1 for syntax services; 3-5 for end-to-end behavior | Editing and debugging support without changing ordinary invocations |

Steps 4 and 5 can proceed in parallel once the bound representation is stable. Compiler paths below are relative to `src\Compilers\CSharp\Portable` unless otherwise stated.

`GUARD001` and `GUARD002` are documentation IDs. As each diagnostic is introduced, allocate a compiler error in `Errors\ErrorCode.cs`, add a localized message in `CSharpResources.resx` and return `false` in `ErrorFacts.IsBuildOnlyDiagnostic` so the editor can report it.

Use one example throughout the compiler work:

```csharp
static int ParseOrDefault(string input)
{
    guard (int.TryParse(input, out var value)) else return -1;
    return value;
}
```

Follow `value` from declaration through symbol lookup and definite assignment to the emitted local. Verify that `"42"` returns `42` and `"bad"` returns `-1`. Replace `return -1;` with `{ }` to trigger GUARD001. Then try `goto Done;` with `Done:` on `return value;`. Expect GUARD002 alone: the jump would reach the return after a failed parse without falling through, and `TryParse` assigns `value` even on failure.

## 1. Parse the statement without reserving `guard`

Add `GuardKeyword` and `GuardStatement` to `Syntax\SyntaxKind.cs` without renumbering existing kinds. Update the contextual keyword tables in `Syntax\SyntaxKindFacts.cs`, including lookup, classification, enumeration and token text.

Define `GuardStatementSyntax : StatementSyntax` in `Syntax\Syntax.xml`. Include `AttributeLists`, `GuardKeyword`, `OpenParenToken`, `Condition`, `CloseParenToken`, `ElseKeyword` and `Statement`. Make the last two children required. Prefer direct children over reusing `ElseClauseSyntax`: existing consumers such as `CSharpIfLikeStatementGenerator` assume that an `ElseClauseSyntax` belongs to an `IfStatementSyntax`.

In `Parser\LanguageParser.cs`, recognize the form in `TryParseStatementStartingWithIdentifier`. Only consider an unescaped contextual `guard` followed by `(`. Look for `else` immediately after the matching `)` in the token stream, accounting for nested expressions. Do not consume tokens or retain speculative diagnostics if the lookahead fails. Use `ParseExpressionForParenthesizedConstruct` and `ParseEmbeddedStatement` for the actual parse.

| Input | Expected parse |
| --- | --- |
| `guard(F(x));` or `@guard(x);` | Ordinary invocation |
| `if (a) guard(b); else Work();` | Invocation followed by the outer `if`'s `else` |
| `guard (F(x)) /* reason */ else return;` | Guard with a single embedded statement |
| `if (a) guard (b) else return; else Work();` | The first `else` belongs to the guard, the second to the `if` |
| `guard (x) else` followed by `}` | Guard with a missing statement; recover without consuming `}` |

Parse the unambiguous statement consistently across language versions. Leave the feature-availability check to binding.

**Checkpoint:** Add parser tests under `src\Compilers\CSharp\Test\Syntax\Parsing` for the table, block bodies, malformed conditions, top-level statements and scripts. Incrementally replace `;` with `else return;` and back; compare each tree and its diagnostics with a fresh parse.

## 2. Bind the condition and establish scope

Define `BoundGuardStatement` in `BoundTree\BoundNodes.xml` with `Condition`, `ElseStatement` and `DoesNotSurvive="LocalRewriting"`. Retain the guard syntax. Dispatch to `BindGuardStatement` in `Binder\Binder_Statements.cs`, using `BindBooleanExpression` and `BindPossibleEmbeddedStatement`. Do not synthesize `!condition` or introduce a new exit target.

Add a feature name in `Errors\MessageID.cs` and `CSharpResources.resx`. Propose `LanguageVersion.Preview` as the initial availability gate, not a numbered release. In `BindGuardStatement`, check availability on the `guard` token. Never gate an ordinary invocation.

Follow the `if` paths in `LocalBinderFactory`, `LocalScopeBinder` and `ExpressionVariableFinder`. Discover declarations in the condition, not in the failure body, when collecting locals for the enclosing block. Handle the guard itself as an embedded statement when appropriate. Check script field discovery in `SourceMemberContainerSymbol`, scope boundaries in `LookupPosition`, captures in `LambdaUtilities` and embedded-statement handling in `RefSafetyAnalysis`.

### Prohibit `goto` throughout the failure body

In `Binder.BindGoto`, check whether the `GotoStatementSyntax` occurs in the `Statement` of any enclosing `GuardStatementSyntax`. Report **GUARD002** once on `GotoKeyword` at the first such match. All three forms (`goto label`, `goto case` and `goto default`) share this entry point. Check syntax ancestry even across local functions and anonymous functions. Do not use reachability, jump direction or the target to decide whether to report the error.

Continue ordinary binding for error recovery and existing diagnostics. Checking each source jump once avoids rescanning nested failure bodies or reporting the same jump for multiple guards. Do not apply the ban to compiler-generated branches.

**Checkpoint:** In an earlier language version, verify that `guard (x) else return;` reports a feature-availability error on `guard` and `guard(x);` does not.

An `out var` or pattern variable in a block-level guard denotes the same symbol in the condition, failure body and following statements where in scope. A local declared inside the failure block does not escape it. Verify name collisions, captures, an embedded guard, invalid Boolean conditions and ordinary exit restrictions against the corresponding `if`.

Test all three `goto` forms, a forward jump, a retry, a target inside the body, unreachable jumps and jumps nested in guards, local functions and lambdas. Verify one GUARD002 per `goto`, including multiple jumps in one body. A missing label also produces CS0159. Check that `goto` outside failure bodies remains unaffected.

## 3. Analyze ordinary flow and validate the failure body

### Ordinary flow

Add a guard visitor to `FlowAnalysis\AbstractFlowPass.cs`. Visit the condition, save `StateWhenTrue`, visit the body under `StateWhenFalse` and join its normal exit state with the saved state. Do not discard the body's exit state merely because a valid guard would not fall through. Analysis must also work on invalid code in the editor.

Preserve pending branches to their actual targets. Test `&&` and `||` with `out` variables, early returns with `out` parameters, conditional access, patterns and `[NotNullWhen(true)]`. Check both successful reads and expected errors or warnings on the opposite path.

### Guard validation

Integrate the fall-through check with `ControlFlowPass`, before implicit method returns or lowering. Assume entry to each failure body is reachable, even under `guard (true)` or in dead code. Respect ordinary reachability *inside* that body. Keep this assumption separate from unreachable-code warnings, definite assignment and nullable analysis.

Report **GUARD001** once on `else` if the body's end point is reachable from that entry. Skip this check for a missing statement, not for a written empty block. A prohibited `goto` does not suppress the fall-through check.

**Checkpoint:** Verify diagnostics and exact spans through compilation and semantic-model queries without emit. Test partial exits, infinite loops with and without a reachable `break`, `[DoesNotReturn]`, `await`, `yield return`, `yield break` and unreachable guards. Include switch sections, top-level statements, unbraced guards and nested functions.

Verify that an [internal jump followed by fall-through](diagnostics.md#guard002-goto-in-a-guards-else-body) produces both errors. A [loop retry using `continue`](examples.md#retrying-with-a-loop) must remain valid.

## 4. Expose the statement to analyzers

Prefer reusing `IConditionalOperation` in `Operations\CSharpOperationFactory.cs` with the original condition, an implicit empty block for `WhenTrue` and the written failure body for `WhenFalse`. `WhenTrue` is required by the existing interface. The implicit block is an operation-tree representation only; it creates neither a source scope nor a lowering requirement.

Review this choice with API consumers, particularly analyzers that assume a statement-form conditional always has `IfStatementSyntax`. Consider a dedicated operation kind only if the existing interface cannot represent the semantics safely. Verify `ControlFlowGraphBuilder.VisitConditional` in `src\Compilers\Core\Portable\Operations` produces the expected edges without introducing a dependency from compiler diagnostics on the public control-flow graph.

**Checkpoint:** Test `GetOperation`, `GetDeclaredSymbol`, `LookupSymbols`, `AnalyzeControlFlow` and `AnalyzeDataFlow`. Compare operation trees and control-flow graphs for a return, a loop exit, a body that falls through and a prohibited `goto`. The guard must retain its source syntax; generated labels must not appear as user-written jumps.

## 5. Lower and emit the guard

Implement `LocalRewriter.VisitGuardStatement` following the [local rewrite](lowering.md#local-rewriting). Rewrite the condition and body once. Emit a `BoundStatementList` containing a `BoundConditionalGoto` with `JumpIfTrue` set to `true`, the failure body, a hidden sequence point and a fresh continuation label. Leave subsequent statements in their original block.

Add guard hooks to `Instrumenter` and `CompoundInstrumenter`. In `DebugInfoInjector`, give the conditional branch a sequence point from `guard` through `)`, excluding `else`, and preserve Edit and Continue condition remapping. In `CodeCoverageInstrumenter`, record condition execution separately from execution of the body.

**Checkpoint:** Use `CompileAndVerify` for observable behavior and `VerifyIL` for representative optimized methods. Check side effects, short-circuiting, overloaded and dynamic truth tests, exceptions, retries with `continue`, mixed loop exits, lambda returns, cleanup, async resumption and consecutive guards in an iterator. Compare the [parse example](lowering.md#expected-code-generation) with its positive `if` equivalent. Verify Debug sequence points and coverage on both paths; do not require every condition to emit a single `brtrue`.

## 6. Integrate editor support

Add version-aware `guard` completion in statement contexts. Extend `ElseKeywordRecommender` for an unfinished guard header, accounting for the fact that before `else` is typed the parser may still see an invocation. Preserve completion after ordinary `if` statements. Pair `guard` and `else` in keyword highlighting and apply existing embedded-statement formatting and indentation rules.

Update breakpoint selection and Edit and Continue statement matching for the header and failure body. Check that `if`-specific refactorings do not treat a guard as an `if`. A new refactoring to convert early exits into guards is separate work.

**Checkpoint:** Test typing a guard from an empty statement position, editing it back to a call, formatting both body forms, stepping through either path and editing a condition during debugging. Keep `guard` classified as an identifier in calls and declarations.

## Integration checks

Run these checks as the relevant changes land, from the repository root:

- Regenerate compiler sources and tests after XML or error-code changes with `dotnet run --file eng\generate-compiler-code.cs`. Review the generated diff and update `PublicAPI.Unshipped.txt` for the affected public syntax and visitor APIs.
- After resource changes, run `dotnet msbuild src\Compilers\CSharp\Portable\Microsoft.CodeAnalysis.CSharp.csproj /t:UpdateXlf`.
- Build the affected projects with `-p:RunAnalyzersDuringBuild=true`. Run focused tests in the C# syntax, semantic, operation and emit projects, then the affected editor suites. Use the existing `LabeledBreakContinue` tests as a model for separating parsing, binding, semantic-model and emit coverage.
- Before enabling the feature, build `Compilers.slnf` and `Ide.slnf` and run the affected suites without a guard-only filter. Verify that existing code using `guard` as an identifier still compiles under earlier language versions.
