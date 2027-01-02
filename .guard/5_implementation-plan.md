# C# `guard` implementation plan

[Concept](1_concept.md) · [Examples](2_examples.md) · [Diagnostics](3_diagnostics.md) · [Lowering](4_lowering.md) · **Implementation plan** · [Proposal](6_proposal.md)

This plan translates the [language proposal](6_proposal.md#detailed-design) into reviewable Roslyn changes. Use the [examples](2_examples.md) and [diagnostics](3_diagnostics.md) as acceptance cases. The [lowering design](4_lowering.md) describes a proposed implementation, not an additional language requirement.

## Delivery order

Treat the phases as review boundaries on a feature branch, not independently releasable language versions. Add tests with each phase. Do not enable the feature for users until valid guards can pass through every compiler stage and invalid guards are rejected before emit. No runtime changes are required.

| Phase | Depends on | Deliverable |
| --- | --- | --- |
| [1. Syntax](#phase-1-parse-the-statement-without-reserving-guard) | [Design decisions](#design-decisions-to-settle-first) | Compatible parsing and recovery |
| [2. Binding](#phase-2-bind-the-guard-and-preserve-variable-scopes) | 1 | Bound guard, version check, and variable scopes |
| [3. Flow](#phase-3-implement-flow-analysis-and-guard-diagnostics) | 2 | Ordinary flow analysis and both guard diagnostics without emit |
| [4. Semantic APIs](#phase-4-expose-the-guard-through-semantic-apis) | 2; verify against 3 | Operations, control-flow graphs, and symbol queries |
| [5. Lowering](#phase-5-lower-to-a-conditional-branch-and-preserve-debugging) | 2; require 3 before emit | Executable code, sequence points, and coverage |
| [6. Editor](#phase-6-integrate-editor-support) | 1 for syntax services; 3–5 for integration | Editing and debugging support |

Once the bound node is stable, semantic API and lowering work can proceed in parallel. Compiler paths below are relative to `src\Compilers\CSharp\Portable` unless otherwise stated.

### Running example

Use [`ParseOrDefault` from the proposal](6_proposal.md#summary) throughout the phases. Trace `value` from its declaration through symbol lookup and definite assignment to the [emitted local](4_lowering.md#example-il). Compare with `if (int.TryParse(input, out var value)) { } else return -1;`. Both versions must return `42` for `"42"` and `-1` for `"bad"`.

Replace `return -1;` with `{ }` to isolate `GUARD001`. Separately, replace it with `goto Done;` and label the following return `Done: return value;`. Expect only `GUARD002`: the jump leaves the body without falling through, and `TryParse` assigns `value` on both paths.

## Design decisions to settle first

Confirm the [open questions](6_proposal.md#open-questions) about versioning and semantic APIs. Use the following design constraints when evaluating implementation choices:

- **Grammar and compatibility:** confirm the [contextual syntax](1_concept.md#syntax), [diagnostic recovery](3_diagnostics.md#parsing-and-diagnostic-recovery), and initial language-version gate.
- **Condition and scope:** use the [Boolean test and scope rules of `if`](4_lowering.md#binding-scope-and-flow-analysis), without negating the condition.
- **`GUARD001`:** choose how to [assume entry to the failure body](4_lowering.md#flow-analysis-versus-guard-reachability) without changing ordinary flow. `RegionReachableWalker` alone inherits the actual incoming reachability.
- **`GUARD002`:** check [resolved targets within the same function](3_diagnostics.md#nested-bodies-and-unreachable-jumps), not syntax ancestry alone.
- **Operation tree:** confirm that [reusing `IConditionalOperation`](4_lowering.md#operation-tree-and-analyzer-support) preserves source syntax and meets analyzer requirements.

## Phase 1: Parse the statement without reserving `guard`

- Add `GuardKeyword` and `GuardStatement` to `Syntax\SyntaxKind.cs` without renumbering existing kinds. Update contextual keyword lookup, classification, enumeration, and token text in `Syntax\SyntaxKindFacts.cs`.
- Define `GuardStatementSyntax : StatementSyntax` in `Syntax\Syntax.xml` with `AttributeLists`, `GuardKeyword`, `OpenParenToken`, `Condition`, `CloseParenToken`, `ElseKeyword`, and `Statement`. Prefer required direct children for the last two so consumers of `ElseClauseSyntax` can continue to assume an `if` parent.
- In `LanguageParser.TryParseStatementStartingWithIdentifier`, look ahead from an unescaped contextual `guard` followed by `(`. Require `else` as the next token after the matching `)`, accounting for nested expressions. On failure, leave no consumed tokens or speculative diagnostics. Use `ParseExpressionForParenthesizedConstruct` and `ParseEmbeddedStatement` for the actual parse.
- Parse the unambiguous form consistently across language versions. Check availability in binding, not during lookahead.

| Input | Expected parse |
| --- | --- |
| `guard(F(x));`, `guard (x);`, `@guard(x);` | Ordinary invocations |
| `if (a) guard(b); else Work();` | Invocation; `else` belongs to the `if` |
| `guard (F(x)) /* reason */ else return;` | Guard with an embedded return |
| `if (a) guard (b) else return; else Work();` | First `else` belongs to the guard, second to the `if` |
| `if (a) guard (b) else if (c) return; else throw new Exception();` | First `else` belongs to the guard, second to the [inner `if`](2_examples.md#an-if-as-the-failure-body) |
| `guard (x) else` followed by `}` | Missing statement; leave `}` for the enclosing block |
| `guard (x) else ;` or `guard (x) else { }` | Written empty statement or block, not a missing body |

**Exit criteria:** cover the table, malformed conditions, blocks, top-level statements, and scripts in `src\Compilers\CSharp\Test\Syntax\Parsing`. Incrementally replace `;` in `guard(x);` with `else return;` and back. Each tree and its diagnostics must match a fresh parse. Build with regenerated syntax and updated public API baselines.

## Phase 2: Bind the guard and preserve variable scopes

- Add `BoundGuardStatement` in `BoundTree\BoundNodes.xml` with `Condition`, `ElseStatement`, and `DoesNotSurvive="LocalRewriting"`. Retain the source syntax and normal error state.
- Add the feature entry in `Errors\MessageID.cs` and `CSharpResources.resx`. Propose `LanguageVersion.Preview` as the initial gate. In `Binder\Binder_Statements.cs`, dispatch to `BindGuardStatement` and check availability on the `guard` token. Never gate ordinary invocations.
- Use `BindBooleanExpression` and `BindPossibleEmbeddedStatement`, following `BindIfStatement`. Preserve implicit Boolean conversions, overloaded truth operators, dynamic conditions, and ordinary diagnostics. Do not introduce a new exit target.
- Follow the `if` paths in `LocalBinderFactory`, `LocalScopeBinder`, and `ExpressionVariableFinder`. Collect condition declarations, not failure-block locals, for the enclosing block. Respect the narrower scope of a guard used as an embedded statement.
- Check script fields in `SourceMemberContainerSymbol`, scope boundaries in `LookupPosition`, captures in `LambdaUtilities`, and embedded statements in `RefSafetyAnalysis`.
- Update required bound-tree visitors and switch statements. [Regenerate the bound tree](#integration-and-validation) from `BoundNodes.xml`.

**Exit criteria:** under an earlier language version, `guard (x) else return;` reports a feature error on `guard`, but `guard(x);` does not. Verify symbol identity for `out var` and pattern variables wherever in scope, including the failure body. Compare name collisions, captures, nested and unbraced guards, invalid conditions, and ordinary exit restrictions with `if`.

## Phase 3: Implement flow analysis and guard diagnostics

- In `AbstractFlowPass`, save `StateWhenTrue`, visit the failure body under `StateWhenFalse`, and join its normal exit state with the saved state. Preserve pending branches to their actual targets. For valid guards only the true state continues; do not assume an erroneous body exits.
- Test `&&`, `||`, conditional access, patterns, `out` variables, early returns with `out` parameters, and `[NotNullWhen(true)]`. Contrast [valid reads](2_examples.md#variables-scope-and-flow-analysis) with [unassigned reads](3_diagnostics.md#definite-assignment-on-each-path), including a [jump around the guard](3_diagnostics.md#bypassing-a-guard).
- Implement `GUARD001` with a reachability-only analysis seeded as reachable at the `else` body entry. Preserve the containing member's label and region context, and report only whether the body's end point is reachable. Do not leak its assumed-entry state or unreachable-code diagnostics into normal flow analysis.
- Integrate with `ControlFlowPass` before `FlowAnalysisPass.Rewrite` can append an implicit return. Report `GUARD001` once on `else` if the end point is reachable. Skip a missing statement, not a written empty statement or block.
- Implement `GUARD002` on resolved source `goto`, `goto case`, and `goto default` targets. Check nested guard-body boundaries and unreachable jumps. Allow internal jumps and exclude generated branches. In a nested local function or lambda, check only guards within that function.
- Treat `GUARD001` and `GUARD002` as documentation IDs. Allocate compiler errors in `Errors\ErrorCode.cs`, add localized messages in `CSharpResources.resx`, and classify both as non-build-only in `ErrorFacts.IsBuildOnlyDiagnostic`. Verify exact spans through compilation and semantic-model queries without emit, including one report on the `goto` keyword per offending jump.
- Cover [failure paths and jump targets](1_concept.md#failure-paths), partial exits, constants, and unreachable guards. For [nested constant guards](3_diagnostics.md#fall-through-in-a-nested-guard), assert exactly which `else` keywords receive `GUARD001`. Verify an unresolved target produces its ordinary label diagnostic without `GUARD002`.
- Compare [existing C# diagnostics](3_diagnostics.md#existing-c-diagnostics) with the equivalent `if`. In particular, preserve `CS0162` for unreachable code and `CS0642` for a written empty statement even when `GUARD001` also applies.

**Exit criteria:** an internal jump followed by fall-through produces only `GUARD001`; a conditional external jump with a fall-through path produces [both diagnostics](3_diagnostics.md#when-both-checks-fail). Verify loops with and without reachable `break`, retries via `continue`, `[DoesNotReturn]`, `await`, `yield return`, and `yield break`, including guards in switch sections and nested functions.

## Phase 4: Expose the guard through semantic APIs

- In `Operations\CSharpOperationFactory.cs`, map the guard to `IConditionalOperation` with the original condition, an implicit empty block for the required `WhenTrue`, and the written failure body for `WhenFalse`. The implicit block creates neither a source scope nor a lowering requirement.
- Audit consumers that cast statement-form conditionals to `IfStatementSyntax`. Verify `ControlFlowGraphBuilder.VisitConditional` produces the expected edges without making compiler diagnostics depend on the public control-flow graph.
- For `guard (true) else LogWarning();`, verify that `AnalyzeControlFlow` on the failure body reports `StartPointIsReachable` and `EndPointIsReachable` as `false` while the semantic model still reports `GUARD001` on `else`. This checks the [separation of the two analyses](4_lowering.md#flow-analysis-versus-guard-reachability).

**Exit criteria:** test `GetOperation`, `GetDeclaredSymbol`, `LookupSymbols`, `AnalyzeControlFlow`, and `AnalyzeDataFlow`. Compare operation trees and graphs for a return, a loop exit, fall-through, and a prohibited jump. Preserve the guard syntax and actual incoming reachability, not the assumed entry used for `GUARD001`.

## Phase 5: Lower to a conditional branch and preserve debugging

- Implement the [local rewrite](4_lowering.md#local-rewriting) in `LocalRewriter.VisitGuardStatement`. Visit the bound condition and body once, branch on true to a fresh continuation label, keep the body in the enclosing flow, and hide the generated boundary. Do not add an artificial exit or scope.
- Keep a guard-aware visitor because `VisitIfStatement` assumes `IfStatementSyntax`. Optionally extract shared one-arm conditional-goto construction with an explicit branch sense; existing `if` lowering must retain its current false-branch behavior.
- Preserve source-level diagnostics before lowering and ensure generated conditional branches are never treated as source `goto` statements.
- Add hooks to `Instrumenter` and `CompoundInstrumenter`. In `DebugInfoInjector`, span `guard` through `)` excluding `else`, preserve body sequence points and Edit and Continue condition remapping, and hide synthetic labels. In `CodeCoverageInstrumenter`, record condition execution separately from body execution.
- Verify `SpillSequenceSpiller`, async rewriting, iterator rewriting, exception regions, cleanup, and structured exits work with the generated branch and continuation.
- Add Release code-generation tests for single conditions, short-circuiting, overloaded and dynamic conditions, constants, and consecutive guards. Assert evaluation order and call counts rather than requiring one branch opcode.
- Add Debug tests for stepping and sequence points, and coverage tests proving a successful guard does not mark its failure body as executed.

**Exit criteria:** emitted behavior matches `if (condition) { } else body` for valid programs. Cover the [verification cases](4_lowering.md#verification), including side effects, exits, cleanup, suspension, and source debugging.

## Phase 6: Integrate editor support

- Offer version-aware `guard` completion in statement contexts. Extend `ElseKeywordRecommender` for an unfinished header, which may still parse as an invocation before `else` is typed. Preserve ordinary `if` completion.
- Pair `guard` and `else` in keyword highlighting. Apply existing formatting and indentation rules for blocks and embedded statements. Keep `guard` classified as an identifier in calls and declarations.
- Update breakpoint selection and Edit and Continue statement matching for the header and body. Keep `if`-specific refactorings from treating guards as `if` statements. A conversion refactoring is out of scope.

**Exit criteria:** test typing a guard from an empty statement position, editing it back to a call, formatting both body forms, stepping through either path, and editing a condition during debugging.

## Integration and validation

Run these checks from the repository root as each phase lands:

- Regenerate compiler sources and tests after XML or error-code changes with `dotnet run --file eng\generate-compiler-code.cs`. Update `PublicAPI.Unshipped.txt` for public syntax and visitor APIs.
- After resource changes, run `dotnet msbuild src\Compilers\CSharp\Portable\Microsoft.CodeAnalysis.CSharp.csproj /t:UpdateXlf`.
- Build affected projects with `-p:RunAnalyzersDuringBuild=true`. Follow the `LabeledBreakContinue` tests for separating parser, binding, semantic-model, operation, and emit coverage. Use `CompileAndVerify` for behavior and `VerifyIL` for representative optimized methods.
- Run focused compiler and editor tests, including async, iterator, and instrumentation coverage. Before enabling the feature, build `Compilers.slnf` and `Ide.slnf`, run the broader C# compiler and affected editor suites without a guard-only filter, and verify existing identifier uses under earlier language versions.
- Review `PublicAPI.Unshipped.txt`, diagnostic resources and translations, generated syntax/bound-tree outputs, and the final diff. Do not hand-edit generated files.
- Update the proposal documents if implementation decisions differ from this plan, especially operation-tree representation, variable scope, `GUARD001` entry seeding, or `goto` target boundaries.

**Completion criteria:** builds and affected suites pass; no generated, API, or resource updates are missing; diagnostics, runtime control flow, semantic APIs, editing, and debugging are covered.
