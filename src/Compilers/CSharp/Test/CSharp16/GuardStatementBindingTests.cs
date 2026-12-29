// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class GuardStatementBindingTests : CSharpTestBase
{
    [Fact]
    public void Availability()
    {
        const string source = """
            class C
            {
                void M(bool x, System.Action<bool> guard)
                {
                    guard(x);
                    guard (x) else return;
                }
            }
            """;
        CreateCompilation(source, parseOptions: TestOptions.Regular15).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_FeatureInPreview, "guard").WithArguments("guard statements").WithLocation(6, 9));
        CreateCompilation(source, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics();
    }

    [Fact]
    public void ConditionLocal()
    {
        var comp = CreateCompilation("""
            class C
            {
                int M(string input)
                {
                    guard (int.TryParse(input, out var n) && n > 0) else return n;
                    System.Func<int> f = () => n;
                    return f();
                }
            }
            """, parseOptions: TestOptions.RegularPreview);
        comp.VerifyDiagnostics();
        var tree = comp.SyntaxTrees.Single();
        var model = comp.GetSemanticModel(tree);
        var nodes = tree.GetRoot().DescendantNodes();
        var local = model.GetDeclaredSymbol(nodes.OfType<SingleVariableDesignationSyntax>().Single());
        Assert.Equal(SymbolKind.Local, local!.Kind);
        var references = nodes.OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == "n").ToArray();
        Assert.Equal(3, references.Length);
        foreach (var reference in references)
        {
            Assert.Equal(local, model.GetSymbolInfo(reference).Symbol);
        }
    }

    [Fact]
    public void ScriptField()
    {
        var comp = CreateSubmission("""
            guard (int.TryParse("1", out var n)) else throw new System.Exception();
            int result = n;
            """, parseOptions: TestOptions.Script.WithLanguageVersion(LanguageVersion.Preview));
        comp.VerifyDiagnostics();
        var tree = comp.SyntaxTrees.Single();
        var model = comp.GetSemanticModel(tree);
        var nodes = tree.GetRoot().DescendantNodes();
        var field = model.GetDeclaredSymbol(nodes.OfType<SingleVariableDesignationSyntax>().Single());
        Assert.Equal(SymbolKind.Field, field!.Kind);
        Assert.Equal(field, model.GetSymbolInfo(nodes.OfType<IdentifierNameSyntax>().Single(n => n.Identifier.ValueText == "n")).Symbol);
    }

    [Fact]
    public void EmbeddedScopesAndExistingErrors()
    {
        CreateCompilation("""
            class C
            {
                void M(bool b, object value)
                {
                    if (b) guard (value is string s) else { int i = 1; _ = i; return; }
                    _ = s;
                    _ = i;
                    guard (42) else continue;
                    guard (value is string text) else return;
                    _ = text.Length;
                    int text = 1;
                }
            }
            """, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_NameNotInContext, "s").WithArguments("s"),
            Diagnostic(ErrorCode.ERR_NameNotInContext, "i").WithArguments("i"),
            Diagnostic(ErrorCode.ERR_NoImplicitConv, "42").WithArguments("int", "bool"),
            Diagnostic(ErrorCode.ERR_NoBreakOrCont, "continue;"),
            Diagnostic(ErrorCode.ERR_LocalDuplicate, "text").WithArguments("text").WithLocation(11, 13),
            Diagnostic(ErrorCode.WRN_UnreferencedVarAssg, "text").WithArguments("text"));
    }

    [Theory]
    [InlineData("guard (b) else goto Done; Done: return;")]
    [InlineData("Retry: guard (b) else goto Retry;")]
    [InlineData("guard (b) else { goto Done; Done: return; }")]
    [InlineData("guard (b) else { guard (b) else goto Done; return; } Done: return;")]
    [InlineData("guard (b) else { void F() { goto L; L: return; } F(); return; }")]
    [InlineData("guard (b) else { System.Action f = () => { goto L; L: return; }; f(); return; }")]
    [InlineData("switch (b) { case true: guard (b) else goto default; break; default: break; }")]
    [InlineData("switch (b) { case true: guard (b) else goto case false; break; case false: break; }")]
    public void ProhibitedJump(string statement)
    {
        CreateCompilation($"class C {{ void M(bool b) {{ {statement} }} }}", parseOptions: TestOptions.RegularPreview)
            .VerifyDiagnostics(Diagnostic(ErrorCode.ERR_GotoInGuard, "goto"));
    }

    [Fact]
    public void AllJumpsEvenWhenUnreachable()
    {
        CreateCompilation("""
            class C
            {
                void M(bool b)
                {
                    if (b) goto Done;
                    guard (true) else { if (b) goto Done; goto Missing; }
                Done: return;
                }
            }
            """, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.WRN_UnreachableCode, "if"),
            Diagnostic(ErrorCode.ERR_GotoInGuard, "goto").WithLocation(6, 36),
            Diagnostic(ErrorCode.ERR_GotoInGuard, "goto").WithLocation(6, 47),
            Diagnostic(ErrorCode.ERR_LabelNotFound, "Missing").WithArguments("Missing"));
    }
}
