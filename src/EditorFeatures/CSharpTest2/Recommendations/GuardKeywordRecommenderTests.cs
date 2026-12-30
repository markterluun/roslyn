// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.Editor.CSharp.UnitTests.Recommendations;

[Trait(Traits.Feature, Traits.Features.KeywordRecommending)]
public sealed class GuardKeywordRecommenderTests : KeywordRecommenderTests
{
    [Fact]
    public Task AtStatementStart()
        => VerifyKeywordAsync(AddInsideMethod("$$"));

    [Fact]
    public Task AtTopLevel()
        => VerifyKeywordAsync("$$");

    [Fact]
    public Task EmbeddedStatement()
        => VerifyKeywordAsync(AddInsideMethod("guard (b) else $$"));

    [Fact]
    public Task NotInExpression()
        => VerifyAbsenceAsync(AddInsideMethod("var x = $$"));

    [Fact]
    public Task NotBeforePreview()
        => VerifyAbsenceAsync(AddInsideMethod("$$"), CSharp15ParseOptions, CSharp15ScriptParseOptions);
}
