using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Stryker.Abstractions;
using Stryker.Abstractions.Baseline;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;
using Stryker.Utilities;

namespace Stryker.Configuration.Options;

public class StrykerOptions : IStrykerOptions
{
    /// <summary>
    /// A custom settable path to the msBuild exe for .NET Framework projects. When null stryker will search for the path itself.
    /// </summary>
    public string? MsBuildPath { get; init; }

    /// <summary>
    /// when true: adjust Stryker logic to make it easier to analyse/debug
    /// </summary>
    public bool DiagMode { get; init; }

    /// <summary>
    /// The path of the project currently being tested. In the context of solution runs this is custom for each project
    /// </summary>
    public string ProjectPath { get; init; }

    /// <summary>
    /// When true, stryker is mutating all projects in a solution
    /// </summary>
    /// <returns></returns>
    public bool IsSolutionContext => SolutionPath != null && FilePathUtils.NormalizePathSeparators(WorkingDirectory) == FilePathUtils.NormalizePathSeparators(Path.GetDirectoryName(SolutionPath));

    /// <summary>
    /// The path of the root of the scope of stryker.
    /// In the context of a solution run this will be the root of the solution.
    /// In the context of a project run this will be the root of the project under test
    /// In the context of a multi test project run this will be the root of the project under test
    /// </summary>
    public string WorkingDirectory { get => _workingDirectoryField ?? ProjectPath; init => _workingDirectoryField = value; }

    /// <summary>
    /// The path all output is written to. For example reports and logging files.
    /// </summary>
    public string OutputPath { get; init; }

    /// <summary>
    /// The path of the report files.
    /// </summary>
    public string ReportPath => Path.Combine(OutputPath ?? ".", "reports");

    /// <summary>
    /// A custom settable name for report files.
    /// </summary>
    public string ReportFileName { get; init; }

    /// <summary>
    /// The full path of the solution file. Can be null.
    /// </summary>
    public string? SolutionPath { get; init; }

    /// <summary>
    /// The configuration (in the VS sense) that should be used when building the project under test.
    /// </summary>
    /// <remarks>it may also contain the platform in the form of "configuration|platform"</remarks>
    public string Configuration
    {
        get => _configuration;
        init
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                _configuration = null;
                return;
            }
            var blocks = value.Split('|');
            _configuration = blocks[0];
            if (blocks.Length > 1)
            {
                Platform = blocks[1];
            }
        }
    }

    /// <summary>
    /// The desired platform.
    /// </summary>
    /// <remarks>
    /// Will be <c>null</c> if no platform is specified in <see cref="Configuration"/>.
    /// </remarks>
    public string Platform { get; private set; }

    /// <summary>
    /// The detected target framework for the current project under test.
    /// </summary>
    public string TargetFramework { get; init; }

    /// <summary>
    /// MsBuild properties that should be passed to the build process.
    /// </summary>
    public Dictionary<string, string> BuildProperties { get; init; } = new();

    /// <summary>
    /// The options passed to all logging systems
    /// </summary>
    public ILogOptions LogOptions { get; init; }

    /// <summary>
    /// Mutators should be disabled when their level is higher than this mutation level.
    /// </summary>
    public MutationLevel MutationLevel { get; init; }

    /// <summary>
    /// Used to set colors in the reports and fail stryker if the mutation score is lower than the break value.
    /// </summary>
    public IThresholds Thresholds { get; init; } = new Thresholds() { Break = 0, Low = 60, High = 80 };

    /// <summary>
    /// How many milliseconds should be added to the timeout period when testing mutants.
    /// </summary>
    public int AdditionalTimeout { get; init; }

    /// <summary>
    /// The ratio the estimated test time is multiplied by when calculating the timeout for a mutant.
    /// </summary>
    public double TimeoutRatio { get; init; } = 1.5;

    /// <summary>
    /// Deprecated compatibility value. Stryker uses the language version reported by the project.
    /// </summary>
    public LanguageVersion LanguageVersion { get; init; }

    /// <summary>
    /// This value is used to override max concurrency usage. When set to 4, stryker should spin up 4 test runners in parallel.
    /// </summary>
    public int Concurrency { get; init; }

    /// <summary>
    /// When multiple possible projects are found by stryker, this filter is used to determine the project that should be mutated.
    /// </summary>
    public string SourceProjectName { get; init; }

    /// <summary>
    /// When not empty, use these test projects to test the project under test.
    /// </summary>
    public IEnumerable<string> TestProjects { get; init; } = [];

    /// <summary>
    /// Filters out tests in the project using the given expression.
    /// </summary>
    public string TestCaseFilter { get; init; }

    /// <summary>
    /// The reports that should be activated when stryker is done testing.
    /// </summary>
    public IEnumerable<Reporter> Reporters { get; init; } = [];

    /// <summary>
    /// When true, the baseline feature should be enabled.
    /// </summary>
    public bool WithBaseline { get; init; }

    /// <summary>
    /// When the baseline feature is enabled, this selects the source of the baseline.
    /// </summary>
    public BaselineProvider BaselineProvider { get; init; }

    /// <summary>
    /// The directory the disk baseline provider stores and loads the baseline report from.
    /// A relative path is resolved against <see cref="ProjectPath"/>. Defaults to the stable
    /// StrykerOutput folder so baselines persist across runs.
    /// </summary>
    public string BaselineOutputPath { get; init; }

    /// <summary>
    /// The url to connect to the Azure File Storage API
    /// </summary>
    public string AzureFileStorageUrl { get; init; }

    /// <summary>
    /// The url to connect to the Azure File Storage API
    /// </summary>
    public string AzureFileStorageSas { get; init; }

    /// <summary>
    /// The S3 bucket name to use for baseline storage.
    /// </summary>
    public string S3BucketName { get; init; }

    /// <summary>
    /// Custom endpoint URL for S3-compatible storage (e.g. MinIO, Backblaze B2). When empty, the default AWS endpoint is used.
    /// </summary>
    public string S3Endpoint { get; init; }

    /// <summary>
    /// The region for the S3 bucket (e.g. us-east-1). When empty, the SDK resolves from environment or profile.
    /// </summary>
    public string S3Region { get; init; }

    /// <summary>
    /// The url to connect to the dashboard API
    /// </summary>
    public string DashboardUrl { get; init; }

    /// <summary>
    /// The api key to connect to the dashboard API
    /// </summary>
    public string DashboardApiKey { get; init; }

    /// <summary>
    /// When true the 'since' feature is enabled.
    /// </summary>
    public bool Since { get; init; }

    /// <summary>
    /// When using the 'since' feature this commitish is used to get the changed files from git. Only changed files should be mutated.
    /// </summary>
    public string SinceTarget { get; init; }

    /// <summary>
    /// These files are ignored from detecting changes in test projects.
    /// Context: When using the 'since' feature, all tests are run again if files in the test project change (as these could impact the test results)
    /// When the file is present in this option the tests should not run again as the file does not impact test results.
    /// </summary>
    public IEnumerable<IExclusionPattern> DiffIgnoreChanges { get; init; } = Enumerable.Empty<IExclusionPattern>();

    /// <summary>
    /// When no previous report can be found for the 'since' feature, this commitish is used to se a baseline.
    /// </summary>
    public string FallbackVersion { get; init; }

    /// <summary>
    /// When publishing to the stryker dashboard, sets the project name on the dashboard.
    /// </summary>
    public string ModuleName { get; init; }

    /// <summary>
    /// When set to a value, reports should be opened by the filesystem after the reports have been generated.
    /// </summary>
    public ReportType? ReportTypeToOpen { get; init; }

    /// <summary>
    /// Files that should be mutated or ignored. Uses GLOB as pattern matching. Also parts of files can be ignored by format {10..21}
    /// </summary>
    public IEnumerable<IFilePattern> Mutate { get; init; } = [FilePattern.Parse("**/*")];

    /// <summary>
    /// Method call mutations that should not be tested. The implementation of the method may still be mutated and tested.
    /// </summary>
    public IEnumerable<Regex> IgnoredMethods { get; init; } = [];

    /// <summary>
    /// Method call arguments whose mutations should not be tested: ignore-methods patterns ending in [n].
    /// </summary>
    public IEnumerable<IgnoredMethodArgument> IgnoredMethodArguments { get; init; } = [];

    /// <summary>
    /// Mutations that should not be tested.
    /// </summary>
    public IEnumerable<Mutator> ExcludedMutations { get; init; } = [];

    /// <summary>
    /// Linq expressions mutations that should not be tested.
    /// </summary>
    public IEnumerable<LinqExpression> ExcludedLinqExpressions { get; init; } = [];

    /// <summary>
    /// The optimization mode for coverage analysis for the current run.
    /// </summary>
    public OptimizationModes OptimizationMode { get; init; }

    /// <summary>
    /// This name is used in the dashboard report
    /// Is settable because this version can be detected by using DotNet.ReproducibleBuilds and thus can be overridden by stryker internally
    /// </summary>
    public string ProjectName { get; set; }

    /// <summary>
    /// This projectversion is used in the dashboard report
    /// Is settable because this version can be detected by using DotNet.ReproducibleBuilds and thus can be overridden by stryker internally
    /// </summary>
    public string ProjectVersion { get; set; }

    /// <summary>
    /// Instruct Stryker to break execution when at least one test failed on initial run.
    /// </summary>
    public bool BreakOnInitialTestFailure { get; set; }

    /// <summary>
    /// The test runner to use for executing tests
    /// </summary>
    public TestRunner TestRunner { get; init; }

    /// <summary>
    /// Get/set the mutation id provider
    /// </summary>
    public IProvideId MutantIdProvider {get; set;}

    private readonly string? _workingDirectoryField;
    private string? _configuration;
}
