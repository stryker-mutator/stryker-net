using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;

namespace Stryker.Core.MutantFilters;

public partial class ExcludeFromCodeCoverageFilter : IMutantFilter
{
    public MutantFilter Type => MutantFilter.ExcludeFromCodeCoverage;

    public string DisplayName => "exclude from code coverage filter";

    private readonly Dictionary<MemberDeclarationSyntax, bool> _excludeFromCodeCoverageCache = new();

    public bool Init(IStrykerOptions options) => true;

    public IEnumerable<IMutant> FilterMutants(IEnumerable<IMutant> mutants, IReadOnlyFileLeaf file, IStrykerOptions options) => mutants.Where(m => !Exclude(m.Mutation.OriginalNode, file));
    
    private bool Exclude(SyntaxNode node, IReadOnlyFileLeaf file) => node != null && (HasExcludeFromCodeCoverageAttribute(node, file) || Exclude(node.Parent, file));

    private bool HasExcludeFromCodeCoverageAttribute(SyntaxNode node, IReadOnlyFileLeaf file) =>
        node switch
        {
            MemberDeclarationSyntax m => HasExcludeFromCodeCoverageAttribute(m, file),
            _ => false
        };

    private bool HasExcludeFromCodeCoverageAttribute(MemberDeclarationSyntax m, IReadOnlyFileLeaf file)
    {
        if (_excludeFromCodeCoverageCache.TryGetValue(m, out var cached))
        {
            return cached;
        }

        var result = m.AttributeLists
                   .SelectMany(attr => attr.Attributes)
                   .Any(attr => ExcludeFromCoveragePattern().IsMatch(attr.Name.ToString()))
               || (file.SemanticModel?.GetDeclaredSymbol(m) is { } symbol && symbol.GetAttributes().Any(attr =>
                   attr.AttributeClass?.ToString() ==
                   "System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverageAttribute"));
        _excludeFromCodeCoverageCache[m] = result;
        return result;
    }

    [GeneratedRegex(@"^(?:System\.Diagnostics\.CodeAnalysis\.)?ExcludeFromCodeCoverage(?:Attribute)?$")]
    private static partial Regex ExcludeFromCoveragePattern();
}
