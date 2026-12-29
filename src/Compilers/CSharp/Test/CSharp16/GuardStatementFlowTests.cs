// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class GuardStatementFlowTests : CSharpTestBase
{
    [Theory]
    [InlineData("{}")]
    [InlineData("M(true);")]
    [InlineData("{ if (b) return; }")]
    [InlineData("while (true) { if (b) break; }")]
    [InlineData("try { if (b) return; } finally { M(true); }")]
    public void ReachableEndpoint(string body)
    {
        var comp = CreateCompilation($$"""
            class C
            {
                void M(bool b)
                {
                    guard (b) else {{body}}
                }
            }
            """, parseOptions: TestOptions.RegularPreview);
        var expected = Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(5, 19);
        comp.VerifyDiagnostics(expected);
        comp.GetSemanticModel(comp.SyntaxTrees.Single()).GetDiagnostics().Verify(expected);
    }

    [Fact]
    public void UnreachableEntryIsIsolated()
    {
        CreateCompilation("""
            class C
            {
                void M(bool b)
                {
                    int x;
                    guard (true) else { x = 1; }
                    _ = x;
                    guard (false) else return;
                    guard (b) else { guard (b) else { } }
                    guard (b) else while (true) { }
                }
            }
            """, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(6, 22),
            Diagnostic(ErrorCode.WRN_UnreachableCode, "x").WithLocation(6, 29),
            Diagnostic(ErrorCode.ERR_UseDefViolation, "x").WithArguments("x"),
            Diagnostic(ErrorCode.WRN_UnreachableCode, "guard").WithLocation(9, 9),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(9, 19),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(9, 36));
    }

    [Fact]
    public void BranchTargetsAndIndependentDiagnostics()
    {
        CreateCompilation("""
            class C
            {
                void M(bool b)
                {
                    while (b)
                    {
                        guard (b) else continue;
                        guard (b) else { if (b) break; throw new System.Exception(); }
                        switch (b) { case true: guard (b) else break; return; }
                    }
                    guard (b) else { goto Log; Log: M(false); }
                    guard (b) else while (true) { }
                }
            }
            """, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(11, 19),
            Diagnostic(ErrorCode.ERR_GotoInGuard, "goto").WithLocation(11, 26));
    }

    [Fact]
    public void MissingBody()
    {
        var comp = CreateCompilation("class C { void M(bool b) { guard (b) else } }", parseOptions: TestOptions.RegularPreview);
        comp.GetDiagnostics().Verify(
            Diagnostic(ErrorCode.ERR_InvalidExprTerm, "}").WithArguments("}"),
            Diagnostic(ErrorCode.ERR_SemicolonExpected, "}"));
    }

    [Fact]
    public void TopLevelAndNestedFunctions()
    {
        CreateCompilation("""
            guard (args.Length > 0) else { }
            void F() { guard (args.Length > 0) else { } }
            System.Action f = () => { guard (args.Length > 0) else { } };
            F();
            f();
            """, options: TestOptions.ReleaseExe, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(1, 25),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(2, 36),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(3, 51));
    }

    [Fact]
    public void ResumptionAndNullableAttributesDoNotExit()
    {
        CreateCompilation("""
            class C
            {
                [System.Diagnostics.CodeAnalysis.DoesNotReturn]
                static void Fail() => throw new System.Exception();
                async System.Threading.Tasks.Task M(bool b)
                {
                    guard (b) else Fail();
                    guard (b) else await M(true);
                }
                System.Collections.Generic.IEnumerable<int> F(bool b)
                {
                    guard (b) else yield return 1;
                    guard (b) else yield break;
                }
            }
            """, targetFramework: TargetFramework.NetCoreApp, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(7, 19),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(8, 19),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else").WithLocation(12, 19));
    }

    [Fact]
    public void DefiniteAssignment()
    {
        CreateCompilation("""
            class C
            {
                void M(bool b, string s, out int result)
                {
                    guard (b && int.TryParse(s, out var x)) else { _ = x; return; }
                    result = x;
                    guard (b || int.TryParse(s, out var y)) else { _ = y; return; }
                    _ = y;
                    guard (b && int.TryParse(s, out var z)) else { }
                    _ = z;
                }
            }
            """, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.ERR_UseDefViolation, "x").WithArguments("x"),
            Diagnostic(ErrorCode.ERR_ParamUnassigned, "return;").WithArguments("result"),
            Diagnostic(ErrorCode.ERR_UseDefViolation, "y").WithArguments("y"),
            Diagnostic(ErrorCode.ERR_GuardFallThrough, "else"),
            Diagnostic(ErrorCode.ERR_UseDefViolation, "z").WithArguments("z"));
    }

    [Fact]
    public void NullableBranches()
    {
        CreateCompilation("""
            #nullable enable
            class C
            {
                bool Valid([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s) => s != null;
                int M(string? a, string? b, object? c, string? d)
                {
                    guard (a?.Length > 0) else return 0;
                    guard (Valid(b)) else return b.Length;
                    guard (c is string text) else return 0;
                    return a.Length + b.Length + text.Length + d.Length;
                }
            }
            """, targetFramework: TargetFramework.NetCoreApp, parseOptions: TestOptions.RegularPreview).VerifyDiagnostics(
            Diagnostic(ErrorCode.WRN_NullReferenceReceiver, "b"),
            Diagnostic(ErrorCode.WRN_NullReferenceReceiver, "d"));
    }
}
