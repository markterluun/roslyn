// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class GuardStatementParsingTests
{
    [Theory]
    [InlineData(SourceCodeKind.Regular)]
    [InlineData(SourceCodeKind.Script)]
    public void NestedCondition(SourceCodeKind kind)
    {
        const string source = "guard (F((a, b), G(x))) /* reason */ else { return; }";
        var tree = SyntaxFactory.ParseSyntaxTree(source, TestOptions.Regular14.WithKind(kind));
        Assert.Empty(tree.GetDiagnostics());
        var guard = tree.GetRoot().DescendantNodes().OfType<GuardStatementSyntax>().Single();
        Assert.Equal("F((a, b), G(x))", guard.Condition.ToString());
        Assert.Equal(SyntaxKind.GuardKeyword, guard.GuardKeyword.Kind());
        Assert.Equal(SyntaxKind.ElseKeyword, guard.ElseKeyword.Kind());
        Assert.IsType<BlockSyntax>(guard.Statement);
        Assert.Equal(source, guard.ToFullString());
    }

    [Theory]
    [InlineData("guard(F(x));")]
    [InlineData("guard (x);")]
    [InlineData("@guard(x);")]
    public void Invocation(string invocation)
    {
        var outer = Assert.IsType<IfStatementSyntax>(SyntaxFactory.ParseStatement($"if (a) {invocation} else Work();"));
        Assert.Empty(outer.GetDiagnostics());
        var statement = Assert.IsType<ExpressionStatementSyntax>(outer.Statement);
        Assert.IsType<InvocationExpressionSyntax>(statement.Expression);
        Assert.Equal(SyntaxKind.IdentifierToken, statement.GetFirstToken().Kind());
        Assert.Equal("Work();", outer.Else!.Statement.ToString());
    }

    [Fact]
    public void EmbeddedGuard()
    {
        var outer = Assert.IsType<IfStatementSyntax>(SyntaxFactory.ParseStatement("if (a) guard (b) else return; else Work();"));
        Assert.Empty(outer.GetDiagnostics());
        Assert.IsType<ReturnStatementSyntax>(Assert.IsType<GuardStatementSyntax>(outer.Statement).Statement);
        Assert.Equal("Work();", outer.Else!.Statement.ToString());
        Assert.IsNotType<GuardStatementSyntax>(SyntaxFactory.ParseStatement("@guard(b) else return;"));
    }

    [Theory]
    [InlineData("{ guard () else return; }")]
    [InlineData("{ guard (x) else }")]
    public void Recovery(string source)
    {
        var block = Assert.IsType<BlockSyntax>(SyntaxFactory.ParseStatement(source));
        var guard = Assert.IsType<GuardStatementSyntax>(block.Statements.Single());
        Assert.True(guard.ContainsDiagnostics);
        Assert.False(block.CloseBraceToken.IsMissing);
        Assert.Equal(source, block.ToFullString());
    }

    [Fact]
    public void IncrementalInvocationAndGuard()
    {
        const string prefix = "guard(F(x))";
        var tree = SyntaxFactory.ParseSyntaxTree(prefix + ";");
        foreach (var suffix in new[] { " else return;", ";" })
        {
            var text = tree.GetText();
            tree = tree.WithChangedText(text.WithChanges(new TextChange(TextSpan.FromBounds(prefix.Length, text.Length), suffix)));
            var fresh = SyntaxFactory.ParseSyntaxTree(prefix + suffix);
            Assert.Empty(fresh.GetDiagnostics());
            Assert.Empty(tree.GetDiagnostics());
            Assert.True(fresh.GetRoot().IsEquivalentTo(tree.GetRoot()));
        }
    }
}
