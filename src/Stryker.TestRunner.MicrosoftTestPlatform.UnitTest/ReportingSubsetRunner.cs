using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Stryker.Abstractions;
using Stryker.Abstractions.Testing;
using Stryker.TestRunner.MicrosoftTestPlatform.Models;
using Stryker.TestRunner.Results;
using Stryker.TestRunner.Tests;

namespace Stryker.TestRunner.MicrosoftTestPlatform.UnitTest;

/// <summary>
/// Stands in for a test host in which only some discovered tests ever report a result, the way NUnit
/// <c>[Explicit]</c> tests are discovered under MTP but neither run nor reported when requested alongside
/// other tests. Runs go through
/// the real <see cref="MicrosoftTestingPlatformRunner.BuildTestRunResult"/> and the shared discovered-test
/// state, so the per-assembly and cross-assembly "every test ran" logic is the one under test.
/// </summary>
internal sealed class ReportingSubsetRunner : MicrosoftTestingPlatformRunner
{
    private readonly ISet<string> _reportingTests;

    public ReportingSubsetRunner(
        Dictionary<string, List<TestNode>> testsByAssembly,
        Dictionary<string, MtpTestDescription> testDescriptions,
        TestSet testSet,
        object discoveryLock,
        ISet<string> reportingTests,
        ILogger? logger = null)
        : base(0, testsByAssembly, testDescriptions, testSet, discoveryLock, logger ?? NullLogger.Instance)
        => _reportingTests = reportingTests;

    public int Runs { get; private set; }

    internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
        string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
    {
        Runs++;
        var discovered = GetDiscoveredTests(assembly);
        if (discovered is null || (testUidFilter is not null && !discovered.Any(testUidFilter)))
        {
            return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((null, false, null));
        }

        var updates = discovered
            .Where(t => testUidFilter is null || testUidFilter(t))
            .Where(t => _reportingTests.Contains(t.Uid))
            .Select(t => new TestNodeUpdate(t with { ExecutionState = "passed" }, string.Empty))
            .ToList();

        var result = BuildTestRunResult(updates, discovered.Count, TimeSpan.FromMilliseconds(1));
        return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((result, false, discovered));
    }

    /// <summary>
    /// Registers <paramref name="uids"/> as discovered in <paramref name="assembly"/>, as discovery does, with
    /// <paramref name="explicitUids"/> flagged as explicit.
    /// </summary>
    public static void Discover(
        Dictionary<string, List<TestNode>> testsByAssembly,
        Dictionary<string, MtpTestDescription> testDescriptions,
        TestSet testSet,
        string assembly,
        string[] uids,
        string[]? explicitUids = null)
    {
        var tests = uids
            .Select(uid => new TestNode(uid, $"Name of {uid}", "action", "discovered", IsExplicit: explicitUids?.Contains(uid) == true))
            .ToList();
        testsByAssembly[assembly] = tests;
        foreach (var test in tests)
        {
            var description = new MtpTestDescription(test);
            testDescriptions[test.Uid] = description;
            testSet.RegisterTest(description.Description);
        }
    }
}
