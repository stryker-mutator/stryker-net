using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Stryker.Core.Instrumentation;

/// <summary>
/// Injects a 'break' statement at the end of a switch section
/// </summary>
/// <remarks>A section must not fall through. When it ends with a statement whose end is unreachable
/// (such as a 'while (true)' loop), a mutation may make that end reachable and the section then fails to compile.</remarks>
internal class EndingBreakEngine : BaseEngine<SwitchSectionSyntax>
{
    public SwitchSectionSyntax InjectBreak(SwitchSectionSyntax section)
    {
        // if the section is empty or already ends with a jump statement, no need to add one
        if (section == null
            || section.Statements.Count == 0
            || section.Statements.Last() is BreakStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax
                or GotoStatementSyntax or ContinueStatementSyntax)
        {
            return section;
        }

        return section.AddStatements(SyntaxFactory.BreakStatement()).WithAdditionalAnnotations(Marker);
    }

    protected override SyntaxNode Revert(SwitchSectionSyntax node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return node.Statements.Last().IsKind(SyntaxKind.BreakStatement) ? node.WithStatements(node.Statements.Remove(node.Statements.Last())).WithoutAnnotations(Marker)
            : throw new InvalidOperationException($"No break at the end of: {node}");
    }

    // cannot erase anything
    protected override bool Erases(SwitchSectionSyntax node, Func<SyntaxNode, bool> predicate) => false;
}
