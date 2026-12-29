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
        // starting from the method's end we look for any mutation that erases either
        // a return statement, a throw expression, a loop jump or an assignment to the variable in question
        if (!string.IsNullOrEmpty(identifierText)
            && ScanErasingMutation(x => IsEarlyExit(x) || IsJumpOutOfLoopAround(x, brokenMutation, identifierText) || x.AssignsThis(identifierText),
                brokenMutation, brokenMutations, mode))
        {
            return true;
        }
        // we failed to find a candidate mutation
        return false;
    }

    private static bool IsEarlyExit(SyntaxNode x) => x is ReturnStatementSyntax or ThrowStatementSyntax;

    // a loop jump skips the rest of its loop (or switch), so it matters only when it comes before the variable use,
    // inside that statement, and its guarding if declares or assigns the variable
    private static bool IsJumpOutOfLoopAround(SyntaxNode x, SyntaxNode use, string name) =>
        x is ContinueStatementSyntax or BreakStatementSyntax
        && x.SpanStart < use.SpanStart
        && x.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault(i => MutantPlacer.FindAnnotations(i).Engine is null) is { } guard
        && guard.DescendantNodes().Any(n => (n is SingleVariableDesignationSyntax d && d.Identifier.ValueText == name) || n.AssignsThis(name))
        && x.Ancestors().FirstOrDefault(a => a is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
            || (x is BreakStatementSyntax && a is SwitchStatementSyntax)) is { } target
        && use.Ancestors().Contains(target);

    private bool ScanErasingMutation(Func<SyntaxNode, bool> predicate,
        SyntaxNode brokenMutation, Collection<SyntaxNode> brokenMutations, ICSharpRollbackProcess.Mode mode)
    {
        var count = brokenMutations.Count;
        do
        {
            // scanning previous siblings
            foreach (var previous in brokenMutation.GetPreviousSiblings().Reverse())
            {
                var mutations = MutantPlacer.GetMutationsEngines(previous);
                // we check if a mutation hides a syntax node matching the predicate
                foreach (var node in mutations.Where(entry => !brokenMutations.Contains(entry.node)
                                                              && entry.engine.Erases(entry.node, predicate)).
                             Select(entry => entry.node))
                {
                    RegisterMutationForRollback(node, brokenMutations);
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
        return count < brokenMutations.Count;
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
            identifierText = identifierNameSyntax.Identifier.Text;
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
