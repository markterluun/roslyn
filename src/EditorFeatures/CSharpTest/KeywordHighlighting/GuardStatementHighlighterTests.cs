// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.KeywordHighlighting;
using Microsoft.CodeAnalysis.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Editor.CSharp.UnitTests.KeywordHighlighting;

[Trait(Traits.Feature, Traits.Features.KeywordHighlighting)]
public sealed class GuardStatementHighlighterTests : AbstractCSharpKeywordHighlighterTests
{
    internal override Type GetHighlighterType()
        => typeof(GuardStatementHighlighter);

    [Fact]
    public Task GuardKeyword()
        => TestAsync("class C { void M() { {|Cursor:[|guard|]|} (x) [|else|] return; } }");

    [Fact]
    public Task ElseKeywordInsideIf()
        => TestAsync("class C { void M() { if (b) [|guard|] (x) {|Cursor:[|else|]|} return; else M(); } }");

    [Fact]
    public Task Invocation()
        => TestAsync("class C { void M() { {|Cursor:guard|}(x); } }");
}
