using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;
using Stryker.Abstractions.Reporting;
using Stryker.Abstractions.Testing;
using Stryker.Core.CoverageAnalysis;
using Stryker.TestRunner.Tests;
using Stryker.Utilities.Buildalyzer;

namespace Stryker.Core.MutationTest;

public interface IMutationTestProcess
{
    MutationTestInput Input { get; }
    void Initialize(MutationTestInput input, IStrykerOptions options, IReporter reporter);
    void Mutate();
    Task<StrykerRunResult> TestAsync(IEnumerable<IMutant> mutantsToTest);
    void Restore();
    void GetCoverage();
    void FilterMutants();
}

public class MutationTestProcess : IMutationTestProcess
{
    public MutationTestInput Input { get; set; }

    private IStrykerOptions _options;
    private IReadOnlyProjectComponent _projectContents;
    private IReporter _reporter;
    private readonly ILogger _logger;
    private readonly IMutationTestExecutor _mutationTestExecutor;
    private readonly ICoverageAnalyser _coverageAnalyser;
    private readonly IMutationProcess _mutationProcess;
    private IReadOnlyDictionary<string, string> _testNames;

    public MutationTestProcess(
        IMutationTestExecutor executor,
        ICoverageAnalyser coverageAnalyzer,
        IMutationProcess mutationProcess,
        ILogger<MutationTestProcess> logger)
    {
        _mutationTestExecutor = executor ?? throw new ArgumentNullException(nameof(executor));
        _mutationProcess = mutationProcess ?? throw new ArgumentNullException(nameof(mutationProcess));
        _coverageAnalyser = coverageAnalyzer ?? throw new ArgumentNullException(nameof(coverageAnalyzer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void Initialize(MutationTestInput input, IStrykerOptions options, IReporter reporter)
    {
        Input = input;
        _options = options;
        _reporter = reporter;
        _projectContents = input.SourceProjectInfo.ProjectContents;
        Input.SourceProjectInfo.BackupOriginalAssembly(Input.SourceProjectInfo.AnalyzerResult);
    }

    public void Mutate()
    {
        _mutationProcess.Mutate(Input, _options);
    }

    public void FilterMutants() => _mutationProcess.FilterMutants(Input);

    public async Task<StrykerRunResult> TestAsync(IEnumerable<IMutant> mutantsToTest)
    {
        if (!MutantsToTest(mutantsToTest))
        {
            return new StrykerRunResult(_options, double.NaN);
        }

        await TestMutantsAsync(mutantsToTest).ConfigureAwait(false);

        return new StrykerRunResult(_options, _projectContents.GetMutationScore());
    }

    public void Restore() => Input.SourceProjectInfo.RestoreOriginalAssembly(Input.SourceProjectInfo.AnalyzerResult);

    private async Task TestMutantsAsync(IEnumerable<IMutant> mutantsToTest)
    {
        var mutantGroups = BuildMutantGroupsForTest(mutantsToTest.ToList());

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = _options.Concurrency };

        await Parallel.ForEachAsync(mutantGroups, parallelOptions, async (mutants, cancellationToken) =>
        {
            var reportedMutants = new HashSet<IMutant>();
            var reportedTests = new HashSet<string>(StringComparer.Ordinal);

            await _mutationTestExecutor.TestAsync(Input.SourceProjectInfo, mutants,
                Input.InitialTestRun.TimeoutValueCalculator,
                (testedMutants, tests, ranTests, outTests) =>
                {
                    RecordReportedTests(reportedTests, ranTests, tests, outTests);
                    return TestUpdateHandler(testedMutants, tests, ranTests, outTests, reportedMutants);
                }).ConfigureAwait(false);

            OnMutantsTested(mutants, reportedMutants, reportedTests);
        }).ConfigureAwait(false);
    }

    private bool TestUpdateHandler(IEnumerable<IMutant> testedMutants, ITestIdentifiers failedTests, ITestIdentifiers ranTests,
        ITestIdentifiers timedOutTest, ISet<IMutant> reportedMutants)
    {
        var testsFailingInitially = Input.InitialTestRun.Result.FailingTests.GetIdentifiers().ToHashSet();
        var continueTestRun = _options.OptimizationMode.HasFlag(OptimizationModes.DisableBail);
        if (testsFailingInitially.Count > 0 && failedTests.GetIdentifiers().Any(id => testsFailingInitially.Contains(id)))
        {
            // some of the failing tests where failing without any mutation
            // we discard those tests
            failedTests = new TestIdentifierList(
                failedTests.GetIdentifiers().Where(t => !testsFailingInitially.Contains(t)));
        }

        foreach (var mutant in testedMutants)
        {
            mutant.AnalyzeTestRun(failedTests, ranTests, timedOutTest, false, false);

            if (mutant.ResultStatus == MutantStatus.Pending)
            {
                continueTestRun = true; // Not all mutants in this group were tested so we continue
            }

            OnMutantTested(mutant, reportedMutants); // Report on mutant that has been tested
        }

        return continueTestRun;
    }

    private static void RecordReportedTests(HashSet<string> reportedTests, params ITestIdentifiers[] testSets)
    {
        lock (reportedTests)
        {
            foreach (var testSet in testSets.Where(set => set is { IsEveryTest: false }))
            {
                reportedTests.UnionWith(testSet.GetIdentifiers());
            }
        }
    }

    private void OnMutantsTested(IEnumerable<IMutant> mutants, ISet<IMutant> reportedMutants, IReadOnlySet<string> reportedTests)
    {
        foreach (var mutant in mutants)
        {
            if (mutant.ResultStatus == MutantStatus.Pending)
            {
                ExplainPendingMutant(mutant, reportedTests);
            }

            OnMutantTested(mutant, reportedMutants);
        }
    }

    private void ExplainPendingMutant(IMutant mutant, IReadOnlySet<string> reportedTests)
    {
        var testNames = LazyInitializer.EnsureInitialized(ref _testNames,
            () => PendingMutantDiagnostics.BuildTestNames(Input.InitialTestRun?.Result?.TestDescriptions ?? []));
        var diagnosis = PendingMutantDiagnostics.Diagnose(mutant, reportedTests, testNames, testNames.Keys);
        mutant.ResultStatusReason = diagnosis.Reason;

        var filterNote = string.IsNullOrWhiteSpace(_options.TestCaseFilter)
            ? string.Empty
            : $" A test-case filter is active ({_options.TestCaseFilter}).";
        _logger.LogWarning(
            "Mutation {Id} was not fully tested: {MissingCount} of its tests reported no result, e.g. {MissingTests}.{FilterNote} " +
            "A test discovered but never run (such as an explicit test) or a theory whose data is not deterministic (its tests get new ids on every test host) can cause this.",
            mutant.Id, diagnosis.MissingCount, string.Join(", ", diagnosis.FirstMissingTests), filterNote);
    }

    private void OnMutantTested(IMutant mutant, ISet<IMutant> reportedMutants)
    {
        if (mutant.ResultStatus == MutantStatus.Pending || reportedMutants.Contains(mutant))
        {
            // skip duplicates or useless notifications
            return;
        }

        _reporter?.OnMutantTested(mutant);
        reportedMutants.Add(mutant);
    }

    private static bool MutantsToTest(IEnumerable<IMutant> mutantsToTest)
    {
        if (!mutantsToTest.Any())
        {
            return false;
        }

        if (mutantsToTest.Any(x => x.ResultStatus != MutantStatus.Pending))
        {
            throw new GeneralStrykerException(
                "Only mutants to run should be passed to the mutation test process. If you see this message please report an issue.");
        }

        return true;
    }

    private IEnumerable<List<IMutant>> BuildMutantGroupsForTest(IReadOnlyCollection<IMutant> mutantsNotRun)
    {
        if (_options.OptimizationMode.HasFlag(OptimizationModes.DisableMixMutants) ||
            !_options.OptimizationMode.HasFlag(OptimizationModes.CoverageBasedTest) ||
            // The MTP runner can only activate a single mutant per test run (one memory-mapped id
            // shared by the whole run), so grouping mutants together would test them with no
            // mutation active at all and falsely report them as survived.
            _options.TestRunner == Stryker.Abstractions.Options.TestRunner.MicrosoftTestPlatform)
        {
            return mutantsNotRun.Select(x => new List<IMutant> { x });
        }

        var blocks = new List<List<IMutant>>(mutantsNotRun.Count);
        var mutantsToGroup = mutantsNotRun.ToList();
        // we deal with mutants needing full testing first
        blocks.AddRange(mutantsToGroup.Where(m => m.AssessingTests.IsEveryTest)
            .Select(m => new List<IMutant> { m }));
        mutantsToGroup.RemoveAll(m => m.AssessingTests.IsEveryTest);

        mutantsToGroup = mutantsToGroup.Where(m => m.ResultStatus == MutantStatus.Pending).ToList();

        var testsCount = Input.InitialTestRun.Result.ExecutedTests.Count;
        mutantsToGroup = mutantsToGroup.OrderBy(m => m.AssessingTests.Count).ToList();
        while (mutantsToGroup.Count > 0)
        {
            // we pick the first mutant
            ITestIdentifierSet usedTests = new TestIdentifierList(mutantsToGroup[0].AssessingTests);
            var nextBlock = new List<IMutant> { mutantsToGroup[0] };
            mutantsToGroup.RemoveAt(0);
            for (var j = 0; j < mutantsToGroup.Count; j++)
            {
                var currentMutant = mutantsToGroup[j];
                var nextSet = currentMutant.AssessingTests;
                if (nextSet.Count + usedTests.Count > testsCount)
                {
                    break;
                }

                if (nextSet.ContainsAny(usedTests))
                {
                    continue;
                }

                // add this mutant to the block
                nextBlock.Add(currentMutant);
                // remove the mutant from the list of mutants to group
                mutantsToGroup.RemoveAt(j--);
                // add this mutant's tests
                usedTests = usedTests.Merge(nextSet);
            }

            blocks.Add(nextBlock);
        }

        if (mutantsNotRun.Count > blocks.Count)
        {
            _logger.LogDebug(
                "Mutations will be tested in {BlocksCount} test runs, instead of {MutantsNotRun}.",
                blocks.Count,
                mutantsNotRun.Count);
        }
        else
        {
            _logger.LogDebug(
                "Mutations will be tested in {BlocksCount} test runs.",
                blocks.Count);
        }


        return blocks;
    }

    public void GetCoverage() => _coverageAnalyser.DetermineTestCoverage(_options, Input.SourceProjectInfo,
        _mutationTestExecutor.TestRunner, _projectContents.Mutants, Input.InitialTestRun.Result.FailingTests);
}
