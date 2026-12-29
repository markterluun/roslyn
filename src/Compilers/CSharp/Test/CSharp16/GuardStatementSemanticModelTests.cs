// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class GuardStatementSemanticModelTests : CSharpTestBase
{
    [Fact]
    public void ScopeAndRegions()
    {
        var comp = CreateCompilation("""
            class C
            {
                int ParseOrDefault(string input)
                {
                    guard (int.TryParse(input, out var value)) else return -1;
                    return value;
                }
            }
            """, parseOptions: TestOptions.RegularPreview);
        comp.VerifyDiagnostics();
        var tree = comp.SyntaxTrees.Single();
        var model = comp.GetSemanticModel(tree);
        var guard = tree.GetRoot().DescendantNodes().OfType<GuardStatementSyntax>().Single();
        var designation = guard.DescendantNodes().OfType<SingleVariableDesignationSyntax>().Single();
        var local = model.GetDeclaredSymbol(designation);
        var read = ((ReturnStatementSyntax)((BlockSyntax)guard.Parent!).Statements.Last()).Expression!;
        Assert.Equal(local, model.LookupSymbols(guard.Statement.SpanStart, name: "value").Single());
        Assert.Equal(local, model.LookupSymbols(read.SpanStart, name: "value").Single());
        Assert.Equal(local, model.GetSymbolInfo(read).Symbol);

        var control = model.AnalyzeControlFlow(guard)!;
        Assert.True(control.Succeeded);
        Assert.True(control.EndPointIsReachable);
        Assert.Same(guard.Statement, control.ExitPoints.Single());
        Assert.False(model.AnalyzeControlFlow(guard.Statement)!.EndPointIsReachable);
        var data = model.AnalyzeDataFlow(guard)!;
        Assert.True(data.Succeeded);
        Assert.Equal(local, data.VariablesDeclared.Single());
        Assert.Equal(local, data.DataFlowsOut.Single());
        Assert.Equal("input", data.DataFlowsIn.Single().Name);
    }

    [Theory]
    [InlineData("return -1;", OperationKind.Return, null)]
    [InlineData("break;", OperationKind.Branch, null)]
    [InlineData("continue;", OperationKind.Branch, null)]
    [InlineData("{ b = true; }", OperationKind.Block, "CS9408")]
    [InlineData("goto Done;", OperationKind.Branch, "CS9409")]
    public void OperationAndGraph(string body, OperationKind kind, string? error)
    {
        var label = body == "goto Done;" ? "Done:" : "";
        var source = $$"""
            class C
            {
                int M(bool b, bool run)
                {
                    while (run)
                    {
                        guard (b) else {{body}}
                        {{label}} return 1;
                    }
                    return 0;
                }
            }
            """;
        var comp = CreateCompilation(source, parseOptions: TestOptions.RegularPreview);
        Assert.Equal(error, comp.GetDiagnostics().SingleOrDefault()?.Id);
        var tree = comp.SyntaxTrees.Single();
        var model = comp.GetSemanticModel(tree);
        var guard = tree.GetRoot().DescendantNodes().OfType<GuardStatementSyntax>().Single();
        var operation = Assert.IsAssignableFrom<IConditionalOperation>(model.GetOperation(guard));
        Assert.Same(guard, operation.Syntax);
        Assert.False(operation.IsImplicit);
        Assert.Same(model.GetOperation(guard.Condition), operation.Condition);
        var success = Assert.IsAssignableFrom<IBlockOperation>(operation.WhenTrue);
        Assert.True(success.IsImplicit);
        Assert.Empty(success.Operations);
        Assert.Empty(success.Locals);
        Assert.Same(model.GetOperation(guard.Statement), operation.WhenFalse);
        Assert.Equal(kind, operation.WhenFalse!.Kind);

        var equivalent = CreateCompilation(source.Replace("guard (b)", "if (b) { }"));
        equivalent.VerifyDiagnostics();
        Assert.Equal(GetGraph(equivalent), GetGraph(comp));

        static string[] GetGraph(CSharpCompilation compilation)
        {
            var tree = compilation.SyntaxTrees.Single();
            var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
            var graph = ControlFlowGraph.Create(method, compilation.GetSemanticModel(tree))!;
            return graph.Blocks.Select(block =>
                $"{block.Kind} {string.Join(",", block.Operations.Select(o => o.Syntax))} " +
                $"{block.BranchValue?.Syntax} {block.ConditionKind} {block.ConditionalSuccessor?.Destination?.Ordinal} " +
                $"{block.FallThroughSuccessor?.Semantics} {block.FallThroughSuccessor?.Destination?.Ordinal}").ToArray();
        }
    }
}
