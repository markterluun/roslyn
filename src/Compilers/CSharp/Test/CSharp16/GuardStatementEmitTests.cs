// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class GuardStatementEmitTests : CSharpTestBase
{
    [Fact]
    public void SequencePoints()
    {
        var comp = CreateCompilation("""
            static class C
            {
                static int M(bool b)
                {
                    guard (b) else return -1;
                    return 1;
                }
            }
            """, options: TestOptions.DebugDll, parseOptions: TestOptions.RegularPreview);
        using var pdb = new MemoryStream();
        comp.EmitToArray(EmitOptions.Default.WithDebugInformationFormat(DebugInformationFormat.PortablePdb), pdbStream: pdb);
        pdb.Position = 0;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb);
        var reader = provider.GetMetadataReader();
        var points = reader.MethodDebugInformation.SelectMany(handle => reader.GetMethodDebugInformation(handle).GetSequencePoints()).ToArray();
        var lines = comp.SyntaxTrees.Single().GetText().Lines;
        Assert.Equal(new[] { "{", "guard (b)", "return -1;", "return 1;", "}" },
            points.Where(p => !p.IsHidden).Select(p => lines[p.StartLine - 1].ToString().Substring(p.StartColumn - 1, p.EndColumn - p.StartColumn)));
        Assert.True(points[2].IsHidden);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Coverage(bool success)
    {
        var source = $$"""
            static class Program
            {
                static void Main()
                {
                    M({{(success ? "true" : "false")}});
                    Microsoft.CodeAnalysis.Runtime.Instrumentation.FlushPayload();
                }
                static int M(bool b)
                {
                    guard (b) else return -1;
                    return 1;
                }
            }
            """ + CSharpInstrumentationChecker.InstrumentationHelperSource;

        var checker = new CSharpInstrumentationChecker();
        checker.Method(3, 1).True().True();
        var method = checker.Method(4, 1, "static int M");
        if (success)
            method.False("return -1;").True("b").True("return 1;");
        else
            method.True("return -1;").True("b").False("return 1;");

        // FlushPayload is itself instrumented.
        checker.Method(6, 1).True().False().True().True().True().True().True().True().True().True().True().True().True().True().True();
        var verifier = CompileAndVerify(source, options: TestOptions.DebugExe, parseOptions: TestOptions.RegularPreview,
            emitOptions: EmitOptions.Default.WithInstrumentationKinds([InstrumentationKind.TestCoverage]),
            expectedOutput: checker.ExpectedOutput);
        checker.CompleteCheck(verifier.Compilation, source);
    }

    [Fact]
    public void ParseOrDefault()
    {
        const string source = """
            class C
            {
                static int ParseOrDefault(string input)
                {
                    guard (int.TryParse(input, out var value)) else return -1;
                    return value;
                }
                static void Main()
                {
                    System.Console.Write(ParseOrDefault("42"));
                    System.Console.Write(ParseOrDefault("bad"));
                }
            }
            """;
        var verifier = CompileAndVerify(source, parseOptions: TestOptions.RegularPreview, expectedOutput: "42-1");
        verifier.VerifyDiagnostics();
        verifier.VerifyIL("C.ParseOrDefault", """
            {
              // Code size       14 (0xe)
              .maxstack  2
              .locals init (int V_0) //value
              IL_0000:  ldarg.0
              IL_0001:  ldloca.s   V_0
              IL_0003:  call       "bool int.TryParse(string, out int)"
              IL_0008:  brtrue.s   IL_000c
              IL_000a:  ldc.i4.m1
              IL_000b:  ret
              IL_000c:  ldloc.0
              IL_000d:  ret
            }
            """);
        var equivalent = CompileAndVerify(source.Replace("guard (int.TryParse(input, out var value))", "if (int.TryParse(input, out var value)) { }"), expectedOutput: "42-1");
        Assert.Equal(equivalent.VisualizeIL("C.ParseOrDefault"), verifier.VisualizeIL("C.ParseOrDefault"));
    }

    [Fact]
    public void TruthTests()
    {
        CompileAndVerify("""
            using System;
            using System.Data.SqlTypes;
            class C
            {
                public static bool operator true(C value) { Console.Write("T"); return false; }
                public static bool operator false(C value) => throw new Exception();
                public static bool operator !(C value) => throw new Exception();
                static int Test(C value) { guard (value) else return 1; return 0; }
                static int Dynamic(dynamic value) { guard (value) else return 2; return 0; }
                static int Sql(SqlBoolean value) { guard (value) else return 3; return 0; }
                static void Main()
                {
                    Console.Write(Test(new C()));
                    Console.Write(Dynamic(new C()));
                    Console.Write(Sql(SqlBoolean.Null));
                }
            }
            """, references: [CSharpRef], parseOptions: TestOptions.RegularPreview, expectedOutput: "T1T23").VerifyDiagnostics();
    }

    [Fact]
    public void ExistingInvocation()
    {
        CompileAndVerify("""
            class C
            {
                static void guard(bool b) => System.Console.Write(b);
                static void Main()
                {
                    bool b = true;
                    if (b) guard(b); else guard(false);
                    @guard(!b);
                }
            }
            """, parseOptions: TestOptions.Regular15, expectedOutput: "TrueFalse").VerifyDiagnostics();
    }

    [Fact]
    public void EvaluationAndCleanup()
    {
        CompileAndVerify("""
            using System;
            class C : IDisposable
            {
                public void Dispose() => Console.Write("D");
                static bool Test(string s, bool b) { Console.Write(s); return b; }
                static void Run(bool a, bool b)
                {
                    using var c = new C();
                    try
                    {
                        guard (Test("A", a) && (Test("B", b) || Test("C", true))) else { Console.Write("F"); return; }
                        Console.Write("S");
                    }
                    finally { Console.Write("E"); }
                }
                static void Main()
                {
                    Run(false, true);
                    Run(true, true);
                    Run(true, false);
                    foreach (var s in new[] { "bad", "1", "0", "2" })
                    {
                        guard (int.TryParse(s, out var n)) else continue;
                        guard (n > 0) else break;
                        Func<int> f = () => { guard (n == 1) else return -1; return n; };
                        Console.Write(f());
                    }
                }
            }
            """, parseOptions: TestOptions.RegularPreview, expectedOutput: "AFEDABSEDABCSED1").VerifyDiagnostics();
    }

    [Fact]
    public void SuspensionAndExceptions()
    {
        CompileAndVerify("""
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            class C
            {
                static async Task<bool> Check(int i)
                {
                    Console.Write(i);
                    await Task.Yield();
                    if (i < 0) throw new Exception();
                    return i > 0;
                }
                static async Task Run(int i)
                {
                    guard (await Check(i)) else { await Task.Yield(); Console.Write("F"); return; }
                    Console.Write("S");
                }
                static IEnumerable<int> Items(int i)
                {
                    guard (i >= 0) else yield break;
                    guard (i > 0) else { yield return 9; yield break; }
                    yield return i;
                }
                static async Task Main()
                {
                    for (int i = -1; i <= 1; i++)
                    {
                        try { await Run(i); } catch (Exception) { Console.Write("X"); }
                        foreach (int value in Items(i)) Console.Write(value);
                    }
                }
            }
            """, parseOptions: TestOptions.RegularPreview, options: TestOptions.DebugExe, expectedOutput: "-1X0F91S1").VerifyDiagnostics();
    }
}
