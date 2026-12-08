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
    private static IDiffProvider _diffProvider;
    private static IGitInfoProvider _gitInfoProvider;
    private static IBaselineProvider _baselineProvider;

    public static IMutantFilter Create(IStrykerOptions options, MutationTestInput mutationTestInput,
        IDiffProvider diffProvider = null, IBaselineProvider baselineProvider = null,
        IGitInfoProvider gitInfoProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _diffProvider = diffProvider;
        _baselineProvider = baselineProvider;
        _gitInfoProvider = gitInfoProvider;

        return new BroadcastMutantFilter(DetermineEnabledMutantFilters(options, mutationTestInput));
    }

    private static IEnumerable<IMutantFilter> DetermineEnabledMutantFilters(IStrykerOptions options, MutationTestInput input)
    {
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
                _baselineProvider ?? BaselineProviderFactory.Create(options), _gitInfoProvider ?? new GitInfoProvider(options)));
        }
        if (options.Since || options.WithBaseline)
        {
            enabledFilters.Add(new SinceMutantFilter(_diffProvider ?? new GitDiffProvider(options, [.. input.SourceProjectInfo.TestProjectsInfo.TestProjects.Select(p => p.ProjectDirectory)], input.TestRunner.GetTests(input.SourceProjectInfo))));
        }
        if (options.ExcludedLinqExpressions.Any())
        {
            enabledFilters.Add(new ExcludeLinqExpressionFilter());
        }

        return enabledFilters;
    }

    private sealed class ByMutantFilterType : IComparer<IMutantFilter>
    {
        public int Compare(IMutantFilter x, IMutantFilter y) => x?.Type.CompareTo(y?.Type) ?? -1;
    }
}
