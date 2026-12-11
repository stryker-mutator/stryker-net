using System;
using System.Collections.Generic;
using System.Linq;
using Stryker.Abstractions.Baseline;
using Stryker.Abstractions.Options;
using Stryker.Core.Baseline.Providers;
using Stryker.Core.DiffProviders;
using Stryker.Core.MutationTest;

namespace Stryker.Core.MutantFilters;

public static class MutantFilterFactory
{
    public static IMutantFilter Create(IStrykerOptions options, MutationTestInput mutationTestInput,
        IDiffProvider diffProvider = null, IBaselineProvider baselineProvider = null,
        IGitInfoProvider gitInfoProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var enabledFilters = new SortedSet<IMutantFilter>(new ByMutantFilterType()) {
            new FilePatternMutantFilter(options),
            new IgnoredMethodMutantFilter(),
            new IgnoreMutationMutantFilter(),
            new ExcludeFromCodeCoverageFilter(),
            new IgnoreBlockMutantFilter(),
        };

        if (options.WithBaseline)
        {
            enabledFilters.Add(new BaselineMutantFilter(options,
                baselineProvider ?? BaselineProviderFactory.Create(options), gitInfoProvider ?? new GitInfoProvider(options)));
        }
        if (options.Since || options.WithBaseline)
        {
            enabledFilters.Add(new SinceMutantFilter(diffProvider ?? new GitDiffProvider(options, [.. mutationTestInput.SourceProjectInfo.TestProjectsInfo.TestProjects.Select(p => p.ProjectDirectory)], mutationTestInput.TestRunner.GetTests(mutationTestInput.SourceProjectInfo))));
        }
        if (options.ExcludedLinqExpressions.Any())
        {
            enabledFilters.Add(new ExcludeLinqExpressionFilter());
        }

        var determineEnabledMutantFilters = (IEnumerable<IMutantFilter>)enabledFilters;
        return new BroadcastMutantFilter(determineEnabledMutantFilters);
    }

    private sealed class ByMutantFilterType : IComparer<IMutantFilter>
    {
        public int Compare(IMutantFilter x, IMutantFilter y) => x?.Type.CompareTo(y?.Type) ?? -1;
    }
}
