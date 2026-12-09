using System;
using System.Linq;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions.Options;
using Stryker.Utilities.Logging;

namespace Stryker.Core.Baseline.Providers;

public class GitInfoProvider : IGitInfoProvider
{
    private readonly IStrykerOptions _options;
    private readonly ILogger<GitInfoProvider> _logger;

    public IRepository Repository { get; }

    public string RepositoryPath { get; }

    public GitInfoProvider(IStrykerOptions options, IRepository repository = null, ILogger<GitInfoProvider> logger = null)
    {
        _options = options;
        _logger = logger ?? ApplicationLogging.LoggerFactory.CreateLogger<GitInfoProvider>();

        if (!options.Since)
        {
            return;
        }

        Repository = repository ?? FindRepository();
        RepositoryPath = Repository.Info.WorkingDirectory;
    }

    private IRepository FindRepository() =>
        string.IsNullOrEmpty(LibGit2Sharp.Repository.Discover(_options.ProjectPath))
            ? throw new InputException("Could not locate git repository. Unable to determine git diff to filter mutants. Did you run inside a git repo? If not please disable the 'since' feature.")
            : new Repository(LibGit2Sharp.Repository.Discover(_options.ProjectPath));

    public string GetCurrentBranchName()
    {
        string branchName = null;
        if (Repository?.Branches?.FirstOrDefault(b => b.IsCurrentRepositoryHead) is { } identifiedBranch)
        {
            _logger.LogDebug("{BranchName} identified as current branch", identifiedBranch.FriendlyName);
            branchName = identifiedBranch.FriendlyName;
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            _logger.LogDebug("Could not locate the current branch name, using project version instead: {ProjectVersion}", _options.ProjectVersion);
            branchName = _options.ProjectVersion;
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            throw new InputException("Unfortunately we could not determine the branch name automatically. Please set the dashboard project version option to your current branch.");
        }
        return branchName;
    }

    public Commit DetermineCommit()
        => GetTargetCommit() ?? throw new InputException($"No branch or tag or commit found with given target {_options.SinceTarget}. Please provide a different GitDiffTarget.");

    private Commit GetTargetCommit()
    {
        // It looks like a commit hash, try to find the commit by hash
        var idLooksLikeSha = _options.SinceTarget.All(Uri.IsHexDigit);
        if (_options.SinceTarget.Length == 40 && idLooksLikeSha)
        {
            var commit = Repository.Lookup(new ObjectId(_options.SinceTarget)) as Commit;

            if (commit != null)
            {
                _logger.LogDebug("Found commit {commit} for diff target {gitDiffTarget}", commit.Sha, _options.SinceTarget);
                return commit;
            }
        }
        _logger.LogDebug("Looking for branch matching {gitDiffTarget}", _options.SinceTarget);

        var foundBranchTip = SearchForBranch();
        if (foundBranchTip != null)
        {
            return foundBranchTip;
        }

        _logger.LogDebug("Looking for tag matching {gitDiffTarget}", _options.SinceTarget);
        var tag = Repository.Tags.FirstOrDefault(t => t.Target is Commit && (t.CanonicalName?.Contains(_options.SinceTarget) ?? false));
        var tagCommit = tag?.Target as Commit;
        if (tagCommit != null)
        {
            _logger.LogDebug("Found tag {Tag} for diff target {GitDiffTarget}", tag.CanonicalName, _options.SinceTarget);
            return tagCommit;
        }

        if (!idLooksLikeSha)
        {
            return null;
        }

        _logger.LogDebug("Looking for a SHA starting with {GitDiffTarget}", _options.SinceTarget);
        // this may be an abbreviated commit hash, try to find the commit by hash
        var candidates = Repository.Commits.Where(c => c.Sha.StartsWith(_options.SinceTarget)).ToList();
        switch (candidates.Count)
        {
            case 1:
                _logger.LogDebug("Found commit {Commit} for diff target {GitDiffTarget}", candidates[0].Sha, _options.SinceTarget);
                return candidates[0];
            case > 1:
                throw new InputException($"Multiple commits found with the given target {_options.SinceTarget}. Please provide a longer identifier.");
        }
        return null;
    }

    private Commit SearchForBranch()
    {
        var repositoryBranches = Repository.Branches.ToList();
        if (repositoryBranches.FirstOrDefault(b => b.FriendlyName == _options.SinceTarget) is { } foundBranch)
        {
            _logger.LogDebug("Found branch {Branch} for diff target {GitDiffTarget}", foundBranch.FriendlyName, _options.SinceTarget);
            return foundBranch.Tip;
        }

        foreach (var branch in repositoryBranches)
        {
            try
            {
                if (branch.UpstreamBranchCanonicalName?.Contains(_options.SinceTarget) ?? false)
                {
                    _logger.LogDebug("Matched with upstream canonical name {UpstreamCanonicalName}", branch.UpstreamBranchCanonicalName);
                    return branch.Tip;
                }
                if (branch.CanonicalName?.Contains(_options.SinceTarget) ?? false)
                {
                    _logger.LogDebug("Matched with canonical name {CanonicalName}", branch.CanonicalName);
                    return branch.Tip;
                }
                if (branch.FriendlyName?.Contains(_options.SinceTarget) ?? false)
                {
                    _logger.LogDebug("Matched with friendly name {FriendlyName}", branch.FriendlyName);
                    return branch.Tip;
                }
            }
            catch (ArgumentNullException)
            {
                // Internal error thrown by libgit2sharp which happens when there is no upstream on a branch.
            }
        }

        return null;
    }
}
