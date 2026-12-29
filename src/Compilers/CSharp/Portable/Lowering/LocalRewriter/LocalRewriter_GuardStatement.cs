// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp.Symbols;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal sealed partial class LocalRewriter
    {
        public override BoundNode VisitGuardStatement(BoundGuardStatement node)
        {
            var condition = VisitExpression(node.Condition);
            var body = VisitStatement(node.ElseStatement);
            Debug.Assert(body is not null);

            if (Instrument && !node.WasCompilerGenerated)
            {
                condition = Instrumenter.InstrumentGuardStatementCondition(node, condition, _factory);
            }

            var afterGuard = new GeneratedLabelSymbol("afterGuard");
            BoundStatement branch = new BoundConditionalGoto(condition.Syntax, condition, jumpIfTrue: true, afterGuard);
            if (Instrument && !node.WasCompilerGenerated)
            {
                branch = Instrumenter.InstrumentGuardStatementConditionalGoto(node, branch);
            }

            return new BoundStatementList(node.Syntax,
                [branch, body, BoundSequencePoint.CreateHidden(), new BoundLabelStatement(node.Syntax, afterGuard)],
                node.HasErrors);
        }
    }
}
