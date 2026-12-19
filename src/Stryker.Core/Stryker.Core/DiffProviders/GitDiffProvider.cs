using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using LibGit2Sharp;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.Testing;
using Stryker.Core.Baseline.Providers;
using Stryker.Utilities;

namespace Stryker.Core.DiffProviders;

public class GitDiffProvider : IDiffProvider
{
    public ITestSet Tests { get; }
    private readonly IStrykerOptions _options;
    private readonly IGitInfoProvider _gitInfoProvider;

    public GitDiffProvider(IStrykerOptions options, ITestSet tests, IGitInfoProvider gitInfoProvider = null)
    {
        Tests = tests;
        _options = options;
        _gitInfoProvider = gitInfoProvider ?? new GitInfoProvider(options);
    }

    public DiffResult ScanDiff()
    {
        var diffResult = new DiffResult()
        {
            ChangedSourceFiles = new Collection<string>(),
            ChangedTestFiles = new Collection<string>()
        };

        // A git repository has been detected, calculate the diff to filter
        var repository = _gitInfoProvider.Repository;
        var commit = _gitInfoProvider.DetermineCommit();

        if (commit == null)
        {
            throw new InputException("Could not find a commit to diff. Please check you have provided the correct committish for 'since'.");
        }

        var testProjects = _options.TestProjects.ToList();
        if (!testProjects.Any())
        {
            testProjects.Add(_options.ProjectPath);
        }

        var testPaths = testProjects
            .Select(ToTestProjectFolder)
            .ToArray();

        foreach (var patchChanges in repository.Diff.Compare<Patch>(commit.Tree, DiffTargets.WorkingDirectory))
        {
            var diffPath = FilePathUtils.NormalizePathSeparators(Path.Combine(_gitInfoProvider.RepositoryPath, patchChanges.Path));

            if (testPaths.Any(testPath => diffPath.StartsWith(testPath)))
            {
                diffResult.ChangedTestFiles.Add(diffPath);
            }
            else
            {
                diffResult.ChangedSourceFiles.Add(diffPath);
            }
        }
        RemoveFilteredOutFiles(diffResult);

        return diffResult;
    }

    /// <summary>
    /// Returns the folder whose files belong to a test project, ending in a directory separator.
    /// </summary>
    /// <remarks>
    /// A test project can be given as its project file (the documented form, and the only form
    /// the input validation accepts) or as its folder. Changed files are matched by folder prefix,
    /// so a project file is reduced to the folder that holds it; without this, no changed file
    /// would ever be recognised as a test file.
    /// </remarks>
    private static string ToTestProjectFolder(string testProject)
    {
        var folder = IsProjectFile(testProject) ? Path.GetDirectoryName(testProject) : testProject;
        folder = FilePathUtils.NormalizePathSeparators(folder);

        return folder.EndsWith(Path.DirectorySeparatorChar)
            ? folder
            : folder + Path.DirectorySeparatorChar;
    }

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path).EndsWith("proj", System.StringComparison.OrdinalIgnoreCase);

    private void RemoveFilteredOutFiles(DiffResult diffResult)
    {
        foreach (var glob in _options.DiffIgnoreChanges.Select(d => d.Glob))
        {
            diffResult.ChangedSourceFiles = diffResult.ChangedSourceFiles.Where(diffResultFile => !glob.IsMatch(diffResultFile)).ToList();
            diffResult.ChangedTestFiles = diffResult.ChangedTestFiles.Where(diffResultFile => !glob.IsMatch(diffResultFile)).ToList();
        }
    }
}
