using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis.Text;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;

namespace Stryker.Core.MutantFilters;

/// <summary>
/// Checks if the mutation should be skipped depending on the file and position of the mutation.
/// </summary>
public class FilePatternMutantFilter : IMutantFilter
{
    public MutantFilter Type => MutantFilter.FilePattern;
    public string DisplayName => "mutate filter";
    private readonly IEnumerable<IFilePattern> _includePattern;
    private readonly IEnumerable<IFilePattern> _excludePattern;

    public FilePatternMutantFilter(IStrykerOptions options)
    {
        _includePattern = options.Mutate.Where(x => !x.IsExclude).ToList();
        _excludePattern = options.Mutate.Where(x => x.IsExclude).ToList();
    }

    public bool Init(IStrykerOptions options) => true;

    public IEnumerable<IMutant> FilterMutants(IEnumerable<IMutant> mutants, IReadOnlyFileLeaf file, IStrykerOptions options)
    {
        return mutants.Where(IsMutantIncluded);

        bool IsMutantIncluded(IMutant mutant)
        {
            // Check if the the mutant is included.
            if (!_includePattern.Any(MatchesPattern))
            {
                return false;
            }

            // Check if the mutant is excluded.
            return !_excludePattern.Any(MatchesPattern);

            bool MatchesPattern(IFilePattern pattern)
            {
                // if we do not have the original node, we cannot exclude the mutation according to its location
                if (mutant.Mutation.OriginalNode == null)
                {
                    return false;
                }

                // Convert the node's location to a line-based span to match the :<startLine>:<startCol>:<endLine>:<endCol> pattern format.
                var lineSpan = mutant.Mutation.OriginalNode.GetLocation().GetLineSpan();
                var mutantLineSpan = TextSpan.FromBounds(lineSpan.StartLinePosition.Line, lineSpan.EndLinePosition.Line);

                // We check both the full and the relative path to allow for relative paths.
                return pattern.IsMatch(file.FullPath, mutantLineSpan) ||
                       pattern.IsMatch(file.RelativePath, mutantLineSpan);
            }
        }
    }
}
