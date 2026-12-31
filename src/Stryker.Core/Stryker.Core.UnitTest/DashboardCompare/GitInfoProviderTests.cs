using System;
using System.Collections.Generic;
using System.IO;
using LibGit2Sharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Shouldly;
using Stryker.Abstractions.Exceptions;
using Stryker.Configuration.Options;
using Stryker.Core.Baseline.Providers;

namespace Stryker.Core.UnitTest.DashboardCompare;


[TestClass]
public class GitInfoProviderTests : TestBase
{
    [TestMethod]
    public void DoesNotCheckForRepositoryPathWhenDisabled()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);

        var options = new StrykerOptions()
        {
            Since = false,
        };
        var target = new GitInfoProvider(options, repository.Object);

        target.Repository.ShouldBe(null);
    }

    [TestMethod]
    public void DoesNotCreateNewRepositoryWhenPassedIntoConstructor()
    {
        var options = new StrykerOptions()
        {
            ProjectPath = "C:\\",
        };

        var repository = new Mock<IRepository>(MockBehavior.Strict);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);

        branchCollectionMock.Setup(x => x.Add(It.IsAny<string>(), It.IsAny<string>())).Returns(new Mock<Branch>(MockBehavior.Loose).Object);

        repository.SetupGet(x => x.Branches).Returns(branchCollectionMock.Object);

        Action act = () => new GitInfoProvider(options, repository.Object);

        act.ShouldNotThrow();
    }

    [TestMethod]
    public void ThrowsExceptionIfNoCurrentBranchOrProjectVersionSet()
    {
        // Arrange
        var options = new StrykerOptions();
        var repository = new Mock<IRepository>(MockBehavior.Loose);

        var target = new GitInfoProvider(options, repository.Object);
        // Act
        Action result = () => target.GetCurrentBranchName();

        // Assert
        result.ShouldThrow<InputException>();
    }

    [TestMethod]
    public void TryToDiscoverRepository()
    {
        // Arrange
        var options = new StrykerOptions{
            ProjectPath = Path.GetPathRoot(Path.GetFullPath(".")),
            Since = true
        };

        // Act
        Action result = () => new GitInfoProvider(options);
        // Assert
        result.ShouldThrow<InputException>();
    }

    [TestMethod]
    public void ReturnsCurrentBranch()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();

        branchCollectionMock
            .Setup(x => x.Add(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Mock<Branch>(MockBehavior.Loose).Object);

        branchMock
            .SetupGet(x => x.IsCurrentRepositoryHead)
            .Returns(true);

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("refs/heads/master");

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>
            {
             branchMock.Object
            }).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.GetCurrentBranchName();

        // Assert
        res.ShouldBe("refs/heads/master");

        repositoryMock.Verify();
    }

    [TestMethod]
    public void ReturnsCurrentBranchWhenMultipleBranches()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);
        var branchCollectionMock = BuildBranchCollectionMock("refs/heads/master", "refs/heads/dev");

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);

        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.GetCurrentBranchName();

        // Assert
        res.ShouldBe("refs/heads/master");

        repositoryMock.Verify();
    }

    private static Mock<BranchCollection> BuildBranchCollectionMock(params string[] branchNames)
    {
        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branches = new List<Branch>();
        var commits = new List<Commit>();
        for (var i = 0; i < branchNames.Length; i++)
        {
            var branchMock = new Mock<Branch>();
            branchMock
                .SetupGet(x => x.IsCurrentRepositoryHead)
                .Returns(i == 0);
            branchMock
                .SetupGet(x => x.CanonicalName)
                .Returns(branchNames[i]);
            var commitMock = new Mock<Commit>();
            commitMock.SetupGet(c => c.Message).Returns(branchNames[i]);
            branchMock
                .SetupGet(x => x.Tip)
                .Returns(commitMock.Object);
            commits.Add(commitMock.Object);
            branches.Add(branchMock.Object);
        }

        branchCollectionMock
            .Setup(x => x.Add(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Mock<Branch>(MockBehavior.Loose).Object);

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(branches.GetEnumerator());
        return branchCollectionMock;
    }

    [TestMethod]
    [DataRow("feature")]
    [DataRow("refs/heads/feature")]
    public void ReturnsBestMatchingBranch(string criteria)
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = criteria
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);
        var branchCollectionMock = BuildBranchCollectionMock("refs/heads/master", "refs/heads/feature"
            , "refs/remotes/origin/feature", "refs/heads/feature_1");

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);

        repositoryMock.Setup(x => x.Tags.GetEnumerator()).Returns(((IEnumerable<Tag>)new List<Tag>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.DetermineCommit();

        // Assert
        res.Message.ShouldBe("refs/heads/feature");
    }

    [TestMethod]
    [DataRow("feature", "refs/heads/feature-extra", "refs/heads/feature", "refs/heads/feature")]
    [DataRow("feat", "refs/heads/feature", "refs/heads/other", "refs/heads/feature")]
    [DataRow("feature/login", "refs/heads/team/feature/login", "refs/heads/other/feature/logout", "refs/heads/team/feature/login")]
    [DataRow("feature", "refs/heads/team/feature", "refs/heads/feature", "refs/heads/feature")]
    public void ReturnsBestMatchingBranchForPartialPaths(string criteria, string firstBranch, string secondBranch, string expectedBranch)
    {
        var options = new StrykerOptions { Since = true, SinceTarget = criteria };
        var repository = new Mock<IRepository>();
        repository.SetupGet(x => x.Branches).Returns(BuildBranchCollectionMock(firstBranch, secondBranch).Object);
        repository.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");

        var target = new GitInfoProvider(options, repository.Object);

        target.DetermineCommit().Message.ShouldBe(expectedBranch);
    }

    [TestMethod]
    public void ThrowsWhenMatchingBranchesHaveEqualShortestPaths()
    {
        var options = new StrykerOptions { Since = true, SinceTarget = "feature" };
        var repository = new Mock<IRepository>();
        repository.SetupGet(x => x.Branches).Returns(BuildBranchCollectionMock(
            "refs/heads/alpha/feature", "refs/heads/beta/feature").Object);
        repository.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");

        var target = new GitInfoProvider(options, repository.Object);

        var exception = Should.Throw<InputException>(() => target.DetermineCommit());
        exception.Message.ShouldContain("refs/heads/alpha/feature, refs/heads/beta/feature");
    }

    [TestMethod]
    public void DetermineCommitThrowsStrykerInputException()
    {
        var options = new StrykerOptions
        {
            Since = true,
            SinceTarget = "main"
        };
        var repository = new Mock<IRepository>();

        var branchCollectionMock = new Mock<BranchCollection>();

        branchCollectionMock
           .Setup(x => x.GetEnumerator()).Returns(
            ((IEnumerable<Branch>)new List<Branch>()).GetEnumerator());


        repository.SetupGet(x => x.Branches).Returns(branchCollectionMock.Object);

        var tagCollectionMock = new Mock<TagCollection>();

        tagCollectionMock
            .Setup(x => x.GetEnumerator()).Returns(
                ((IEnumerable<Tag>)new List<Tag>()).GetEnumerator());

        repository.SetupGet(x => x.Tags).Returns(tagCollectionMock.Object);
        repository.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repository.SetupGet(x => x.Commits).Returns(commitLog.Object);
        repository.Setup(x => x.Lookup(It.IsAny<ObjectId>())).Returns((Commit)null);

        var target = new GitInfoProvider(options, repository.Object);

        void act() => target.DetermineCommit();

        Should.Throw<InputException>(act);
    }

    [TestMethod]
    public void LooksUpCommitWhenGitSourceIsFortyCharacters()
    {
        // Arrange
        var sha = "5a6940131b31f6958007ecbc0c51cbc35177f4e0";
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = sha
        };
        var commitMock = new Mock<Commit>();
        var repositoryMock = new Mock<IRepository>();
        var branchCollectionMock = new Mock<BranchCollection>();

        branchCollectionMock
           .Setup(x => x.GetEnumerator()).Returns(
            ((IEnumerable<Branch>)new List<Branch>()).GetEnumerator());

        var tagCollectionMock = new Mock<TagCollection>();

        tagCollectionMock
           .Setup(x => x.GetEnumerator()).Returns(
            ((IEnumerable<Tag>)new List<Tag>()).GetEnumerator());

        repositoryMock.SetupGet(x => x.Branches).Returns(branchCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Tags).Returns(tagCollectionMock.Object);
        repositoryMock.Setup(x => x.Lookup(It.IsAny<ObjectId>())).Returns(commitMock.Object);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var result = target.DetermineCommit();

        // Assert
        result.ShouldNotBeNull();
        repositoryMock.Verify(x => x.Lookup(It.Is<ObjectId>(x => x.Sha == sha)), Times.Once);
    }

    [TestMethod]
    public void LooksUpCommitWhenGitSourceIsSevenCharacters()
    {
        // Arrange
        var sha = "5a6940131b31f6958007ecbc0c51cbc35177f4e0";
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = sha[..7]
        };
        var commitMock = new Mock<Commit>();
        var repositoryMock = new Mock<IRepository>();
        var branchCollectionMock = new Mock<BranchCollection>();

        branchCollectionMock
            .Setup(x => x.GetEnumerator()).Returns(
                ((IEnumerable<Branch>)new List<Branch>()).GetEnumerator());

        var tagCollectionMock = new Mock<TagCollection>();

        tagCollectionMock
            .Setup(x => x.GetEnumerator()).Returns(
                ((IEnumerable<Tag>)new List<Tag>()).GetEnumerator());
        commitMock.SetupGet(x => x.Sha).Returns(sha);
        repositoryMock.SetupGet(x => x.Branches).Returns(branchCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Tags).Returns(tagCollectionMock.Object);
        repositoryMock.Setup(x => x.Lookup(It.IsAny<ObjectId>())).Returns(commitMock.Object);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Commit>)new List<Commit>{commitMock.Object}).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var result = target.DetermineCommit();

        // Assert
        result.Sha.ShouldBe(sha);
        repositoryMock.Verify(x => x.Lookup(It.Is<ObjectId>(x => x.Sha == sha)), Times.Never);
    }

    [TestMethod]
    public void ThrowsWhenGitSourceIsSortShaWithDuplicates()
    {
        // Arrange
        var sha = "5a6940131b31f6958007ecbc0c51cbc35177f4e0";
        var sha1 = "5a6940131b31f6958007ecbc0c51cbc35177f4e2";
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = sha[..7]
        };
        var commitMock = new Mock<Commit>();
        commitMock.SetupGet(x => x.Sha).Returns(sha);
        var commitMock1 = new Mock<Commit>();
        commitMock1.SetupGet(x => x.Sha).Returns(sha1);
        var repositoryMock = new Mock<IRepository>();
        var branchCollectionMock = new Mock<BranchCollection>();

        branchCollectionMock
            .Setup(x => x.GetEnumerator()).Returns(
                ((IEnumerable<Branch>)new List<Branch>()).GetEnumerator());

        var tagCollectionMock = new Mock<TagCollection>();

        tagCollectionMock
            .Setup(x => x.GetEnumerator()).Returns(
                ((IEnumerable<Tag>)new List<Tag>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Branches).Returns(branchCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Tags).Returns(tagCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Commit>)new List<Commit>{commitMock.Object, commitMock1.Object}).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var result = () => target.DetermineCommit();

        // Assert
        result.ShouldThrow<InputException>().Message.ShouldContain("Multiple commits found with the provided short SHA");
    }

    [TestMethod]
    public void ReturnsTip_When_Canonical_Name_Is_GitSource()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = "origin/master"
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();
        var commitMock = new Mock<Commit>();

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("refs/remotes/origin/master");

        branchMock
            .SetupGet(x => x.UpstreamBranchCanonicalName)
            .Returns("refs/heads/master");

        branchMock.SetupGet(x => x.Tip).Returns(commitMock.Object);

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>
            {
             branchMock.Object
            }).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.DetermineCommit();

        // Assert
        res.ShouldNotBeNull();
        res.ShouldBe(commitMock.Object);

        repositoryMock.Verify();
    }

    [TestMethod]
    public void ReturnsTag()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = "theTag"
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var commitMock = new Mock<Commit>();

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>()).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);
        var item = new Mock<Tag>(MockBehavior.Strict);
        item.Setup(t => t.Target).Returns(commitMock.Object);
        item.Setup(t => t.CanonicalName).Returns(options.SinceTarget);
        repositoryMock.Setup(x => x.Tags.GetEnumerator()).Returns(((IEnumerable<Tag>)new List<Tag>
        {
            item.Object
        }).GetEnumerator());
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);
        // Act
        var res = target.DetermineCommit();

        // Assert
        res.ShouldNotBeNull();
        res.ShouldBe(commitMock.Object);
        repositoryMock.Verify();
    }

    [TestMethod]
    public void GetTargetCommit_Does_Not_Throw_NullReferenceException_When_Branch_Is_Null()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = "origin/master"
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);
        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>
            {
             branchMock.Object
            }).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);

        var tagCollectionMock = new Mock<TagCollection>(MockBehavior.Strict);
        var tagMock = new Mock<Tag>();

        tagCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Tag>)new List<Tag>
            {
             tagMock.Object
            }).GetEnumerator());

        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        repositoryMock
            .SetupGet(x => x.Tags)
            .Returns(tagCollectionMock.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        void act() => target.DetermineCommit();

        // Assert
        Should.Throw<InputException>(act);
    }

    [TestMethod]
    public void ReturnsTip_When_Name_Is_GitSource()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = "master"
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();
        var commitMock = new Mock<Commit>();
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("refs/remotes/origin/master");

        branchMock.SetupGet(x => x.Tip).Returns(commitMock.Object);

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>
            {
             branchMock.Object
            }).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.DetermineCommit();

        // Assert
        res.ShouldNotBeNull();
        res.ShouldBe(commitMock.Object);

        repositoryMock.Verify();
    }

    [TestMethod]
    public void ReturnsTip_When_Upstream_Branch_Canonical_Name_Is_GitSource()
    {
        // Arrange
        var options = new StrykerOptions()
        {
            Since = true,
            SinceTarget = "refs/heads/master"
        };
        var repositoryMock = new Mock<IRepository>(MockBehavior.Strict);
        repositoryMock.SetupGet(x => x.Info.WorkingDirectory).Returns("/c/Path/To/Repo");
        var commitLog = new Mock<IQueryableCommitLog>();
        commitLog.Setup(x => x.GetEnumerator()).Returns(((IEnumerable<Commit>)new List<Commit>()).GetEnumerator());
        repositoryMock.SetupGet(x => x.Commits).Returns(commitLog.Object);

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();
        var commitMock = new Mock<Commit>();

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("refs/heads/master");

        branchMock.SetupGet(x => x.Tip).Returns(commitMock.Object);

        branchCollectionMock
            .Setup(x => x.GetEnumerator())
            .Returns(((IEnumerable<Branch>)new List<Branch>
            {
             branchMock.Object
            }).GetEnumerator());

        repositoryMock
            .SetupGet(x => x.Branches)
            .Returns(branchCollectionMock.Object);

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.DetermineCommit();

        // Assert
        res.ShouldNotBeNull();
        res.ShouldBe(commitMock.Object);

        repositoryMock.Verify();
    }
}
