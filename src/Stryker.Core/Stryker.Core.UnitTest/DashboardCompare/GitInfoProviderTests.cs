using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Shouldly;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions;
using Stryker.Configuration.Options;
using Stryker.Core.Baseline.Providers;
using Stryker.Core.UnitTest;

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
            .SetupGet(x => x.FriendlyName)
            .Returns("master");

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
        res.ShouldBe("master");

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

        var branchCollectionMock = new Mock<BranchCollection>(MockBehavior.Strict);
        var branchMock = new Mock<Branch>();
        var branchMock2 = new Mock<Branch>();

        branchCollectionMock
            .Setup(x => x.Add(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Mock<Branch>(MockBehavior.Loose).Object);

        branchMock
            .SetupGet(x => x.IsCurrentRepositoryHead)
            .Returns(true);

        branchMock2
         .SetupGet(x => x.IsCurrentRepositoryHead)
         .Returns(false);

        branchMock
            .SetupGet(x => x.FriendlyName)
            .Returns("master");

        branchMock2
         .SetupGet(x => x.FriendlyName)
         .Returns("dev");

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
        res.ShouldBe("master");

        repositoryMock.Verify();
    }

    [TestMethod]
    public void DetermineCommitThrowsStrykerInputException()
    {
        var options = new StrykerOptions()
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
            .SetupGet(x => x.FriendlyName)
            .Returns("master");

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("origin/master");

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
    public void ReturnsTip_When_Friendly_Name_Is_GitSource()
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
            .SetupGet(x => x.FriendlyName)
            .Returns("master");

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("origin/master");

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
            .SetupGet(x => x.FriendlyName)
            .Returns("master");

        branchMock
            .SetupGet(x => x.CanonicalName)
            .Returns("origin/master");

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

        var target = new GitInfoProvider(options, repositoryMock.Object);

        // Act
        var res = target.DetermineCommit();

        // Assert
        res.ShouldNotBeNull();
        res.ShouldBe(commitMock.Object);

        repositoryMock.Verify();
    }
}
