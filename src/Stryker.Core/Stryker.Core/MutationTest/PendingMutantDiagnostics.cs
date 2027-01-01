using System;
using System.Collections.Generic;
using System.Linq;
using Stryker.Abstractions;
using Stryker.Abstractions.Testing;

namespace Stryker.Core.MutationTest;

/// <summary>
/// Explains why a mutant is still <see cref="MutantStatus.Pending"/> after its test sessions ended: some of
/// its assessing tests never reported a result, so Stryker could not conclude it survived.
/// </summary>
public static class PendingMutantDiagnostics
{
    public const int MaxNamedTests = 5;

    public sealed record Diagnosis(int MissingCount, IReadOnlyList<string> FirstMissingTests)
    {
        public string Reason => MissingCount == 0
            ? "Its tests ran but Stryker could not match their results"
            : $"{MissingCount} of its tests reported no result: {string.Join(", ", FirstMissingTests)}{(MissingCount > FirstMissingTests.Count ? ", ..." : string.Empty)}";
    }

    /// <summary>
    /// Counts the assessing tests of <paramref name="mutant"/> missing from <paramref name="ranTests"/> and names
    /// the first <see cref="MaxNamedTests"/> of them. When the mutant is assessed by every test, the known test
    /// descriptions stand in for its assessing tests.
    /// </summary>
    public static Diagnosis Diagnose(IReadOnlyMutant mutant, IReadOnlySet<string> ranTests,
        IReadOnlyDictionary<string, string> testNames, IEnumerable<string> allTestIds)
    {
        var assessingTests = mutant.AssessingTests.IsEveryTest ? allTestIds : mutant.AssessingTests.GetIdentifiers();
        var missingCount = 0;
        var firstMissing = new List<string>(MaxNamedTests);
        foreach (var testId in assessingTests.Where(id => !ranTests.Contains(id)))
        {
            missingCount++;
            if (firstMissing.Count < MaxNamedTests)
            {
                firstMissing.Add(testNames.TryGetValue(testId, out var name) && !string.IsNullOrEmpty(name) ? name : testId);
            }
        }

        return new Diagnosis(missingCount, firstMissing);
    }

    /// <summary>
    /// Maps test ids to a readable name: the display name when the runner reported one, else the id.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildTestNames(IEnumerable<IFrameworkTestDescription> descriptions)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var description in descriptions ?? [])
        {
            var id = description.Id;
            if (id is not null)
            {
                names.TryAdd(id, description.Description?.Name ?? description.Case?.FullyQualifiedName ?? id);
            }
        }

        return names;
    }
}
