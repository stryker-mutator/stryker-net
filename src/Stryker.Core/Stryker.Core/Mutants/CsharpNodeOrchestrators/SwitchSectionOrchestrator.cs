using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Stryker.Core.Mutants.CsharpNodeOrchestrators;

/// <summary>
/// Orchestrate mutations for switch sections
/// </summary>
internal class SwitchSectionOrchestrator : NodeSpecificOrchestrator<SwitchSectionSyntax, SwitchSectionSyntax>
{
    /// <inheritdoc/>
    /// <remarks>Add an ending break to a mutated section, as a mutation may make the end of the section reachable (e.g. in a 'while (true)' loop).</remarks>
    protected override SwitchSectionSyntax InjectMutations(SwitchSectionSyntax sourceNode, SwitchSectionSyntax targetNode, SemanticModel semanticModel, MutationContext context) =>
        MutantPlacer.GetAllMutations(targetNode).Count == 0 ? targetNode : MutantPlacer.AddEndingBreak(targetNode);
}
