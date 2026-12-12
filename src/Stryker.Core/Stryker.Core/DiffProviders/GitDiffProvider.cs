using System;
using System.Collections.Generic;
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
    private readonly List<string> _testProjects;
    private readonly Commit _commit;

    public GitDiffProvider(IStrykerOptions options, List<string> testProjectFolders, ITestSet tests,
        IGitInfoProvider gitInfoProvider = null)
    {
        Tests = tests;
        _options = options;
        _testProjects = testProjectFolders ?? [];
        _gitInfoProvider = gitInfoProvider ?? new GitInfoProvider(options);
        _commit = _gitInfoProvider.DetermineCommit();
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

        if (_commit == null)
        {
            throw new InputException("Could not find a commit to diff. Please check you have provided the correct committish for 'since'.");
        }

        var testProjects = _testProjects.ToList();
        if (!testProjects.Any())
        {
            testProjects.Add(_options.ProjectPath);
        }

        var testPaths = testProjects
            .Select(testProject => testProject.EndsWith(Path.DirectorySeparatorChar)
                    ? testProject
                    : testProject + Path.DirectorySeparatorChar)
            .ToArray();

        var patchChanges = repository.Diff.Compare<Patch>(_commit.Tree, DiffTargets.WorkingDirectory).ToList();
        foreach (var patchChange in patchChanges)
        {
            var diffPath = FilePathUtils.NormalizePathSeparators(Path.Combine(_gitInfoProvider.RepositoryPath, patchChange.Path));

            if (testPaths.Any(testPath => diffPath.StartsWith(testPath, StringComparison.OrdinalIgnoreCase)))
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

    private void RemoveFilteredOutFiles(DiffResult diffResult)
    {
        foreach (var glob in _options.DiffIgnoreChanges.Select(d => d.Glob))
        {
            diffResult.ChangedSourceFiles = diffResult.ChangedSourceFiles.Where(diffResultFile => !glob.IsMatch(diffResultFile)).ToList();
            diffResult.ChangedTestFiles = diffResult.ChangedTestFiles.Where(diffResultFile => !glob.IsMatch(diffResultFile)).ToList();
        }
    }
}
