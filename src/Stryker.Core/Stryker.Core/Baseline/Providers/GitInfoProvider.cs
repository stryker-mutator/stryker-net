using System;
using System.Collections.Generic;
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
            branchName = identifiedBranch.CanonicalName;
        }

        if (string.IsNullOrWhiteSpace(branchName))
        {
            _logger.LogDebug("Could not locate the current branch name, using project version instead: {ProjectVersion}", _options.ProjectVersion);
            branchName = _options.ProjectVersion;
        }

        return string.IsNullOrWhiteSpace(branchName) ? throw new InputException("Unfortunately we could not determine the branch name automatically. Please set the dashboard project version option to your current branch.") : branchName;
    }

    private enum TargetType
    {
        LocalBranch,
        RemoteBranch,
        Tag,
        Commit,
        Undetermined
    }

    public Commit DetermineCommit()
    {
        // It looks like a commit hash, try to find the commit by hash
        var targetType = IdentifyTargetType();
        switch (targetType)
        {
            // is the user requesting a branch ?
            case TargetType.LocalBranch:
            case TargetType.RemoteBranch:
            {
                var branch = Repository.Branches.FirstOrDefault(b => b.CanonicalName == _options.SinceTarget);
                if (branch != null)
                {
                    _logger.LogDebug("Found branch {branch}.", branch.CanonicalName);
                    return branch.Tip;
                }
                throw new InputException($"No branch found with given target {_options.SinceTarget}. Please provide a valid branch for SinceTarget.");
            }
            // is the user requesting a tag ?
            case TargetType.Tag:
            {
                var commit = Repository.Tags.FirstOrDefault(t => t.CanonicalName == _options.SinceTarget)?.Target as Commit;
                if (commit != null)
                {
                    _logger.LogDebug("Found tag {Tag}.", _options.SinceTarget);
                    return commit;
                }
                throw new InputException($"No tag found with given target {_options.SinceTarget}. Please provide a valid tag name.");
            }
            case TargetType.Commit when _options.SinceTarget.Length == 40:
            {
                // could be a commit hash, try to find the commit by hash
                var commit = Repository.Lookup(new ObjectId(_options.SinceTarget)) as Commit;

                if (commit != null)
                {
                    _logger.LogDebug("Found commit {Commit}.", commit.Sha);
                    return commit;
                }
                break;
            }
        }

        // it can be anything
        return LookForTarget(targetType) ?? throw new InputException($"No branch or tag or commit found with given target {_options.SinceTarget}. Please provide a different GitDiffTarget.");
    }

    private Commit LookForTarget(TargetType targetType)
    {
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

        if (targetType is not TargetType.Commit)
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
                throw new InputException($"Multiple commits found with the provided short SHA {_options.SinceTarget}. Please provide a longer identifier.");
        }

        return null;
    }

    private TargetType IdentifyTargetType()
    {
        var targetType = TargetType.Undetermined;
        // has the user provided a canonical name for a branch or tag? If so, we can try to find the branch or tag by name
        if (_options.SinceTarget.StartsWith("refs/"))
        {
            if (_options.SinceTarget.StartsWith("refs/heads/"))
            {
                targetType = TargetType.LocalBranch;
            }
            else if (_options.SinceTarget.StartsWith("refs/remotes/"))
            {
                targetType = TargetType.RemoteBranch;
            }
            else if (_options.SinceTarget.StartsWith("refs/tags/"))
            {
                targetType = TargetType.Tag;
            }
        }
        else if (_options.SinceTarget.All(Uri.IsHexDigit) && _options.SinceTarget.Length is 7 or 40)
        {
            targetType = TargetType.Commit;
        }

        return targetType;
    }

    /// <summary>
    /// Searches for a branch matching the given target. First it will try to find a branch with the same name, then it will try to find a branch with an upstream or canonical name containing the given target.
    /// </summary>
    /// <returns>The commit of the found branch, or null if no matching branch is found.</returns>
    /// <remarks>branches patterns
    /// refs/heads/... : local branches
    /// refs/remotes/repo/... : remote branches where repo is the ustream reference</remarks>
    private Commit SearchForBranch()
    {
        var repositoryBranches = Repository.Branches.ToList();
        // we parse the name
        var branchName = _options.SinceTarget.Split('/').ToList();
        // discard any refs/ prefix, it has not value
        if (branchName[0] == "refs")
        {
            branchName.RemoveAt(0);
        }

        var searchBranches = GetBranches(branchName, repositoryBranches);
        // we find the branch with the longest matching prefix with the given target
        for (var i = 0; i < branchName.Count; i++)
        {
            var matches = new List<(Branch, List<string>)>();
            var foundMatch = false;
            for (var j = 0; j < searchBranches.Count; j++)
            {
                var (branch, branchParts) = searchBranches[j];
                if (branchParts.Count <= i)
                {
                    // this branch is too short to match, remove it from the search list
                    continue;
                }

                if (branchParts[i] == branchName[i])
                {
                    if (!foundMatch)
                    {
                        // this is an exact match and we have not found an exact match yet, we keep it for now
                        matches.Clear();
                        foundMatch = true;
                    }
                    matches.Add((branch, branchParts));
                }
                else if (branchParts[i].Contains(branchName[i]) && !foundMatch)
                {
                    // this is a partial match and we have not found an exact match yet, we keep it for now
                    matches.Add((branch, branchParts));
                }
                else
                {
                    // remove the non-matching part, in case it is not significant
                    branchParts.RemoveAt(0);
                    j--; //NOSONAR
                }
            }
            // keep looking on relevant branches only, if we found a match, we discard the non-matching branches
            searchBranches = matches;
        }
        if (searchBranches.Count == 0)
        {
            return null;
        }
        // we keep the shortest path
        var candidates = searchBranches.Select( e => e.b).GroupBy(s=> s.CanonicalName.Count(c=> c == '/')).
            OrderBy(g => g.Key).First();
        if (candidates.Count() == 1)
        {
            _logger.LogDebug("Found branch {Branch} for diff target {GitDiffTarget}", candidates.First().CanonicalName,
                _options.SinceTarget);
            return candidates.First().Tip;
        }

        throw new InputException(
            $"Multiple branches found with the given target {_options.SinceTarget}: {string.Join(", ",
                candidates.Select(c => c.CanonicalName))}. Please provide a longer identifier.");
    }

    private static List<(Branch b, List<string>)> GetBranches(List<string> branchName, List<Branch> repositoryBranches)
    {
        var remote = branchName[0] == "remotes";
        var local = !remote && branchName[0] == "heads";
        if (local || remote)
        {
            // discard the remotes or heads prefix, it has no value
            branchName.RemoveAt(0);
        }
        var localBranches = new List<Branch>();
        if (!remote)
        {
            // we look for a local branch with the same name
            localBranches.AddRange(repositoryBranches.Where(b => !b.IsRemote));
        }
        if (!local)
        {
            // we look for a remote branch with the same name
            localBranches.AddRange(repositoryBranches.Where(b => b.IsRemote));
        }
        var searchBranches = localBranches.Where(b => b.CanonicalName!= null).Select(b => (b, b.CanonicalName.Split('/')[2..].ToList())).ToList();
        return searchBranches;
    }
}
