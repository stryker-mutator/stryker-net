using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions;
using Stryker.Core.Helpers;
using Stryker.Core.Instrumentation;
using Stryker.Core.Mutants;
using Stryker.Utilities.Logging;

namespace Stryker.Core.Compiling;

public interface ICompilationContent
{
    IEnumerable<SyntaxTree> SyntaxTrees { get; }

    void ReplaceSyntaxTree(SyntaxTree original, SyntaxTree updated);
}

public interface ICSharpRollbackProcess
{
    IEnumerable<int>? RollbackMutationsInError(ICompilationContent wrapper, ImmutableArray<Diagnostic> diagnostics,
        Mode mode, bool diagMode);

    enum Mode
    {
        Normal,
        Aggressive,
        LastChance
    }
}

/// <summary>
/// Responsible for rolling back all mutations that prevent compiling the mutated assembly
/// </summary>
public class CSharpRollbackProcess : ICSharpRollbackProcess
{
    private List<int> RollBackedIds { get; } = [];
    private ILogger Logger { get; } = ApplicationLogging.LoggerFactory.CreateLogger<CSharpRollbackProcess>();

    public IEnumerable<int>? RollbackMutationsInError(ICompilationContent wrapper, ImmutableArray<Diagnostic> diagnostics,
        ICSharpRollbackProcess.Mode mode, bool diagMode)
    {
        // match the diagnostics with their syntax trees
        var syntaxTreeMapping =
            wrapper.SyntaxTrees.ToDictionary<SyntaxTree, SyntaxTree, ICollection<Diagnostic>>(
                syntaxTree => syntaxTree, _ => new Collection<Diagnostic>());

        foreach (var diagnostic in diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error))
        {
            if (diagnostic.Location.SourceTree == null)
            {
                Logger.LogWarning("General compilation error: {Message}", diagnostic.GetMessage());
                continue;
            }

            syntaxTreeMapping[diagnostic.Location.SourceTree].Add(diagnostic);
        }

        // remove the broken mutations from the syntax trees
        foreach (var syntaxTreeMap in syntaxTreeMapping.Where(x => x.Value.Count != 0))
        {
            var originalTree = syntaxTreeMap.Key;
            Logger.LogDebug("RollBacking mutations from {FilePath}.", originalTree.FilePath);
            if (diagMode)
            {
                DumpBuildErrors(syntaxTreeMap);
                Logger.LogTrace("source {OriginalTree}", originalTree);
            }

            var updatedSyntaxTree = RemoveCompileErrorMutations(originalTree, syntaxTreeMap.Value, mode).SyntaxTree;

            if (updatedSyntaxTree == originalTree)
            {
                Logger.LogWarning("Unable to fix error(s) in file {FilePath}.", originalTree.FilePath);
                return null;
            }

            Logger.LogTrace("RolledBack to {UpdatedSyntaxTree}", updatedSyntaxTree.ToString());

            // update the compiler object with the new syntax tree
            wrapper.ReplaceSyntaxTree(originalTree, updatedSyntaxTree);
        }

        return RollBackedIds;
    }

    // search is this node contains or is within a mutation
    private SyntaxNode FindMutationWithNode(SyntaxNode startNode)
    {
        var info = ExtractMutationInfo(startNode);
        if (info.Id != null)
        {
            return startNode;
        }

        for (var node = startNode; node != null; node = node.Parent)
        {
            info = ExtractMutationInfo(node);
            if (info.Id != null)
            {
                return node;
            }
        }

        // scan within the expression
        return startNode is ExpressionSyntax ? FindMutationInChildren(startNode) : null;
    }

    // search the first mutation within the node
    private static SyntaxNode FindMutationInChildren(SyntaxNode startNode) => MutantPlacer.GetAllMutations(startNode).FirstOrDefault().node;

    private MutantInfo ExtractMutationInfo(SyntaxNode node)
    {
        var info = MutantPlacer.FindAnnotations(node);

        if (info.Engine == null)
        {
            return new MutantInfo();
        }

        Logger.LogDebug("Found mutant {Id} of type '{Type}' controlled by '{Engine}'.", info.Id, info.Type, info.Engine);

        return info;
    }

    private static SyntaxNode FindEnclosingMember(SyntaxNode node)
    {
        for (var currentNode = node; currentNode != null; currentNode = currentNode.Parent)
        {
            if (currentNode.IsKind(SyntaxKind.MethodDeclaration) ||
                currentNode.IsKind(SyntaxKind.GetAccessorDeclaration) ||
                currentNode.IsKind(SyntaxKind.SetAccessorDeclaration) ||
                currentNode.IsKind(SyntaxKind.ConstructorDeclaration))
            {
                return currentNode;
            }
        }

        // return the whole file if not found
        return node.SyntaxTree.GetRoot();
    }

    private List<MutantInfo> ScanAllMutationsIfsAndIds(SyntaxNode node)
    {
        var scan = new List<MutantInfo>();
        foreach (var childNode in node.ChildNodes())
        {
            scan.AddRange(ScanAllMutationsIfsAndIds(childNode));
        }

        var info = ExtractMutationInfo(node);
        if (info.Id != null)
        {
            scan.Add(info);
        }

        return scan;
    }

    private SyntaxNode RemoveCompileErrorMutations(SyntaxTree originalTree, IEnumerable<Diagnostic> diagnosticInfo,
        ICSharpRollbackProcess.Mode mode)
    {
        var rollbackRoot = originalTree.GetRoot();
        // find all if statements to remove
        var brokenMutations = mode == ICSharpRollbackProcess.Mode.LastChance ? [] :
            IdentifyMutationsAndFlagForRollback(diagnosticInfo, rollbackRoot, mode);

        if (brokenMutations.Count == 0)
        {
            // we were unable to identify any mutation that could have caused the build issue(s)
            brokenMutations = ScanForSuspiciousMutations(diagnosticInfo, rollbackRoot);
        }

        return RollTheseMutationsBack(rollbackRoot, brokenMutations);
    }

    // roll back mutations
    private SyntaxNode RollTheseMutationsBack(SyntaxNode rollbackRoot, Collection<SyntaxNode> brokenMutations)
    {
        // mark the broken mutation nodes to track
        var trackedTree = rollbackRoot.TrackNodes(brokenMutations);
        foreach (var brokenMutation in brokenMutations)
        {
            // find the mutated node in the new tree
            var nodeToRemove = trackedTree.GetCurrentNode(brokenMutation);
            if (nodeToRemove == null)
            {
                // already removed
                continue;
            }

            var info = MutantPlacer.FindAnnotations(nodeToRemove);
            if (info.Id.HasValue && info.Id != -1)
            {
                RollBackedIds.Add(info.Id.Value);
            }
            // remove the mutated node using its MutantPlacer remove method and update the tree
            trackedTree = trackedTree.ReplaceNode(nodeToRemove, MutantPlacer.RemoveMutant(nodeToRemove));
        }

        return trackedTree;
    }

    // identify mutations that may have caused compilation errors
    private Collection<SyntaxNode> ScanForSuspiciousMutations(IEnumerable<Diagnostic> diagnostics, SyntaxNode rollbackRoot)
    {
        var suspiciousMutations = new Collection<SyntaxNode>();
        foreach (var diagnostic in diagnostics)
        {
            var brokenMutation = rollbackRoot.FindNode(diagnostic.Location.SourceSpan);
            var initNode = FindEnclosingMember(brokenMutation);
            var scan = ScanAllMutationsIfsAndIds(initNode);

            if (scan.Any(x => x.Type == nameof(Mutator.Block)))
            {
                // we remove all block mutation on first attempt
                foreach (var mutant in scan.Where(x =>
                             x.Type == nameof(Mutator.Block) && !suspiciousMutations.Contains(x.Node)))
                {
                    suspiciousMutations.Add(mutant.Node);
                }
            }
            else
            {
                // we have to remove every mutation
                var errorLocation = diagnostic.Location.GetMappedLineSpan();
                Logger.LogWarning(
                    "An unidentified mutation in {Path} resulted in a compile error (at {Line}:{StartCharacter}) with id: {DiagnosticId}, message: {Message} (Source code: {BrokenMutation})",
                    errorLocation.Path, errorLocation.StartLinePosition.Line,
                    errorLocation.StartLinePosition.Character, diagnostic.Id,
                    diagnostic.GetMessage(), brokenMutation);

                Logger.LogInformation(
                    "Safe Mode! Stryker will remove all mutations in {DisplayName} and mark them as 'compile error'.",
                    DisplayName(initNode));
                // backup, remove all mutations in the node
                foreach (var mutant in scan.Where(mutant => !suspiciousMutations.Contains(mutant.Node)))
                {
                    suspiciousMutations.Add(mutant.Node);
                }
            }
        }

        return suspiciousMutations;
    }

    private static string DisplayName(SyntaxNode initNode) =>
        initNode switch
        {
            MethodDeclarationSyntax method => $"{method.Identifier}",
            ConstructorDeclarationSyntax constructor => $"{constructor.Identifier}",
            AccessorDeclarationSyntax accessor => $"{accessor.Keyword} {accessor.Keyword}",
            not null => initNode.Parent == null ? "whole file" : "the current node",
        };

    private Collection<SyntaxNode> IdentifyMutationsAndFlagForRollback(IEnumerable<Diagnostic> diagnosticInfo,
        SyntaxNode rollbackRoot, ICSharpRollbackProcess.Mode mode)
    {
        var brokenMutations = new Collection<SyntaxNode>();
        foreach (var diagnostic in diagnosticInfo)
        {
            var brokenMutation = rollbackRoot.FindNode(diagnostic.Location.SourceSpan);
            switch (diagnostic.Id)
            {
                // handles uninitialized variables
                case "CS0165" or "CS0177":
                {
                    if (FindMutationCausingUninitializedVariableError(mode, diagnostic, brokenMutation, brokenMutations))
                    {
                        continue;
                    }
                    break;
                }
                // handles missing return statement
                case "CS0161":
                {
                    if (FindMutationCausingFailToReturnValue(mode, brokenMutations, ref brokenMutation))
                    {
                        continue;
                    }

                    // we failed to find a candidate mutation
                    break;
                }
            }
            // general case, assume the diagnostic location is within the mutation.
            RegisterMutationForRollback(FindMutationWithNode(brokenMutation), brokenMutations);
        }

        return brokenMutations;
        // check if the node allows an early exit
    }

    private bool FindMutationCausingFailToReturnValue(ICSharpRollbackProcess.Mode mode, Collection<SyntaxNode> brokenMutations, ref SyntaxNode brokenMutation)
    {
        if (brokenMutation is MethodDeclarationSyntax methodDeclarationSyntax)
        {
            // CS0161 applies to a block, we force the location to its last statement
            brokenMutation = methodDeclarationSyntax.Body!.Statements.Last();
        }

        if (ScanErasingMutation(IsEarlyExit, brokenMutation, brokenMutations, mode))
        {
            return true;
        }

        return false;
    }

    private bool FindMutationCausingUninitializedVariableError(ICSharpRollbackProcess.Mode mode, Diagnostic diagnostic, SyntaxNode brokenMutation,
        Collection<SyntaxNode> brokenMutations)
    {
        var identifierText = ExtractIdentifier(diagnostic, brokenMutation);
        if (string.IsNullOrEmpty(identifierText))
        {
            return false;
        }

        // Check guard-scoped loop jumps before generic early exits so an intervening throw/return
        // does not get blamed ahead of an erased continue/break inside the pattern guard.
        if (diagnostic.Id == "CS0165"
            && ScanErasingMutation(x => IsGuardedLoopJump(x, brokenMutation, identifierText),
                brokenMutation, brokenMutations, mode,
                nodeFilter: n => !n.Contains(brokenMutation),
                stopOnAlreadyFlagged: true))
        {
            return true;
        }

        // starting from the method's end we look for any mutation that erases either
        // a return statement, a throw expression or an assignment to the variable in question
        if (ScanErasingMutation(x => IsEarlyExit(x) || x.AssignsThis(identifierText),
                brokenMutation, brokenMutations, mode))
        {
            return true;
        }
        // we failed to find a candidate mutation
        return false;
    }

    private static bool IsEarlyExit(SyntaxNode x) => x is ReturnStatementSyntax or ThrowStatementSyntax;

    private static bool IsGuardedLoopJump(SyntaxNode node, SyntaxNode diagnosticNode, string identifier)
    {
        if (node is not (ContinueStatementSyntax or BreakStatementSyntax))
        {
            return false;
        }

        var hasGuard = false;
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is SwitchStatementSyntax && node is BreakStatementSyntax)
            {
                return false;
            }

            if (ancestor is AnonymousFunctionExpressionSyntax
                or LocalFunctionStatementSyntax
                or MemberDeclarationSyntax)
            {
                return false;
            }

            if (ancestor is IfStatementSyntax ifStatement
                && MutantPlacer.FindAnnotations(ifStatement).Engine is null
                && !ifStatement.Contains(diagnosticNode)
                && (ifStatement.Parent?.Contains(diagnosticNode) ?? false)
                && ifStatement.Span.End <= diagnosticNode.SpanStart
                && IsInUnassignedBranch(ifStatement, node, identifier))
            {
                hasGuard = true;
            }

            if (ancestor is ForStatementSyntax
                or CommonForEachStatementSyntax
                or WhileStatementSyntax
                or DoStatementSyntax)
            {
                return hasGuard && ancestor.Contains(diagnosticNode);
            }
        }

        return false;
    }

    private static bool IsInUnassignedBranch(IfStatementSyntax ifStatement, SyntaxNode node, string identifier)
    {
        var inThenBranch = ifStatement.Statement.Contains(node);
        if (!inThenBranch && ifStatement.Else?.Statement.Contains(node) != true)
        {
            return false;
        }

        return DefinitelyAssigns(ifStatement.Condition, identifier, whenTrue: !inThenBranch)
            && !DefinitelyAssigns(ifStatement.Condition, identifier, whenTrue: inThenBranch);
    }

    private static bool DefinitelyAssigns(ExpressionSyntax expression, string identifier, bool whenTrue)
    {
        if (expression is ParenthesizedExpressionSyntax { Expression: ConditionalExpressionSyntax conditional }
            && MutantPlacer.FindAnnotations(expression).Engine == nameof(ConditionalInstrumentationEngine))
        {
            return DefinitelyAssigns(conditional.WhenFalse, identifier, whenTrue);
        }

        return expression switch
        {
            ParenthesizedExpressionSyntax parenthesized =>
                DefinitelyAssigns(parenthesized.Expression, identifier, whenTrue),
            PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression) =>
                DefinitelyAssigns(unary.Operand, identifier, !whenTrue),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression) =>
                whenTrue
                    ? DefinitelyAssigns(binary.Left, identifier, true)
                      || DefinitelyAssigns(binary.Right, identifier, true)
                    : DefinitelyAssigns(binary.Left, identifier, false)
                      && (DefinitelyAssigns(binary.Left, identifier, true)
                          || DefinitelyAssigns(binary.Right, identifier, false)),
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression) =>
                whenTrue
                    ? DefinitelyAssigns(binary.Left, identifier, true)
                      && (DefinitelyAssigns(binary.Left, identifier, false)
                          || DefinitelyAssigns(binary.Right, identifier, true))
                    : DefinitelyAssigns(binary.Left, identifier, false)
                      || DefinitelyAssigns(binary.Right, identifier, false),
            IsPatternExpressionSyntax isPattern => PatternDefinitelyAssigns(isPattern.Pattern, identifier, whenTrue),
            _ => false,
        };
    }

    private static bool PatternDefinitelyAssigns(PatternSyntax pattern, string identifier, bool whenTrue)
    {
        var negated = false;
        while (true)
        {
            if (pattern is ParenthesizedPatternSyntax parenthesized)
            {
                pattern = parenthesized.Pattern;
            }
            else if (pattern is UnaryPatternSyntax unary && unary.OperatorToken.IsKind(SyntaxKind.NotKeyword))
            {
                negated = !negated;
                pattern = unary.Pattern;
            }
            else
            {
                break;
            }
        }

        if (!pattern.DescendantNodes()
                .OfType<SingleVariableDesignationSyntax>()
                .Any(d => d.Identifier.ValueText == identifier))
        {
            return false;
        }

        return negated != whenTrue;
    }

    private bool ScanErasingMutation(Func<SyntaxNode, bool> predicate,
        SyntaxNode brokenMutation, Collection<SyntaxNode> brokenMutations, ICSharpRollbackProcess.Mode mode,
        Func<SyntaxNode, bool> nodeFilter = null, bool stopOnAlreadyFlagged = false)
    {
        var count = brokenMutations.Count;
        var alreadyFlagged = false;
        do
        {
            // scanning previous siblings
            foreach (var previous in brokenMutation.GetPreviousSiblings().Reverse())
            {
                var mutations = MutantPlacer.GetMutationsEngines(previous);
                // we check if a mutation hides a syntax node matching the predicate
                foreach (var entry in mutations.Where(entry => (nodeFilter is null || nodeFilter(entry.node))
                                                               && (stopOnAlreadyFlagged || !brokenMutations.Contains(entry.node))
                                                               && entry.engine.Erases(entry.node, predicate)))
                {
                    if (brokenMutations.Contains(entry.node))
                    {
                        if (mode == ICSharpRollbackProcess.Mode.Normal)
                        {
                            return true;
                        }
                        alreadyFlagged = true;
                        continue;
                    }

                    RegisterMutationForRollback(entry.node, brokenMutations);
                    if (mode == ICSharpRollbackProcess.Mode.Normal)
                    {
                        // remove only one in normal mode
                        return true;
                    }
                    // otherwise, remove all found
                }
            }
            // we reached where we are
            brokenMutation = brokenMutation.Parent;

        } while (brokenMutation is not null && brokenMutation is not MemberDeclarationSyntax);
        return alreadyFlagged || count < brokenMutations.Count;
    }

    private string ExtractIdentifier(Diagnostic diagnostic, SyntaxNode brokenMutation)
    {
        var arguments = diagnostic.GetType().GetProperty("Arguments",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) // NOSONAR
            ?.GetValue(diagnostic) as object[];
        var identifierText = arguments?[0] as string;
        if (identifierText != null)
        {
            return identifierText;
        }

        if (diagnostic.Id == "CS0165" && brokenMutation is IdentifierNameSyntax identifierNameSyntax)
        {
            identifierText = identifierNameSyntax.Identifier.ValueText;
        }
        else
        {
            Logger.LogInformation(
                "Unable to extract the identifier for uninitialized variable error, fallback to default rollback logic. Diagnostic: {DiagnosticId}, message: {Message}",
                diagnostic.Id, diagnostic.GetMessage());
        }

        return identifierText;
    }

    private void RegisterMutationForRollback(SyntaxNode mutation, Collection<SyntaxNode> brokenMutations)
    {
        if (mutation == null || brokenMutations.Contains(mutation))
        {
            return;
        }
        if (MutantPlacer.RequiresRemovingChildMutations(mutation))
        {
            var scan = ScanAllMutationsIfsAndIds(mutation);
            foreach (var mutant in scan.Where(mutant => !brokenMutations.Contains(mutant.Node)))
            {
                brokenMutations.Add(mutant.Node);
            }
        }
        else
        {
            brokenMutations.Add(mutation);
        }
    }

    private void DumpBuildErrors(KeyValuePair<SyntaxTree, ICollection<Diagnostic>> syntaxTreeMap)
    {
        Logger.LogDebug("Dumping build error in file");
        var sourceLines = syntaxTreeMap.Key.ToString().Split("\n");
        foreach (var diagnostic in syntaxTreeMap.Value)
        {
            var fileLinePositionSpan = diagnostic.Location.GetMappedLineSpan();
            Logger.LogDebug("Error :{Message}, {fileLinePositionSpan}",
                diagnostic.GetMessage(), fileLinePositionSpan);
            for (var i = Math.Max(0, fileLinePositionSpan.StartLinePosition.Line - 1);
                 i <= Math.Min(fileLinePositionSpan.EndLinePosition.Line + 1, sourceLines.Length - 1);
                 i++)
            {
                Logger.LogDebug("{index}: {sourceLine}", i + 1, sourceLines[i]);
            }
        }

        Logger.LogDebug(Environment.NewLine);
    }
}
