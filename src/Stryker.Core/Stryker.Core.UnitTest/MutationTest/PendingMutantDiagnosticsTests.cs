using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Shouldly;
using Stryker.Abstractions.Testing;
using Stryker.Core.Mutants;
using Stryker.Core.MutationTest;
using Stryker.TestRunner.Tests;

namespace Stryker.Core.UnitTest.MutationTest;

[TestClass]
public class PendingMutantDiagnosticsTests : TestBase
{
    private static readonly IReadOnlyDictionary<string, string> NoNames = new Dictionary<string, string>();

    [TestMethod]
    public void ShouldCountAndNameTheAssessingTestsWithoutResult()
    {
        var mutant = new Mutant { AssessingTests = new TestIdentifierList("t1", "t2", "t3") };
        var names = new Dictionary<string, string> { ["t2"] = "Tests.Second" };

        var diagnosis = PendingMutantDiagnostics.Diagnose(mutant, new HashSet<string> { "t1" }, names, []);

        diagnosis.MissingCount.ShouldBe(2);
        diagnosis.FirstMissingTests.ShouldBe(["Tests.Second", "t3"], ignoreOrder: true);
        diagnosis.Reason.ShouldStartWith("2 of its tests reported no result: ");
        diagnosis.Reason.ShouldNotEndWith("...");
    }

    [TestMethod]
    public void ShouldCapTheNamedTestsButCountThemAll()
    {
        var ids = Enumerable.Range(0, 20).Select(i => $"t{i}").ToArray();
        var mutant = new Mutant { AssessingTests = new TestIdentifierList(ids) };

        var diagnosis = PendingMutantDiagnostics.Diagnose(mutant, new HashSet<string>(), NoNames, []);

        diagnosis.MissingCount.ShouldBe(20);
        diagnosis.FirstMissingTests.Count.ShouldBe(PendingMutantDiagnostics.MaxNamedTests);
        diagnosis.Reason.ShouldStartWith("20 of its tests reported no result: ");
        diagnosis.Reason.ShouldEndWith(", ...");
    }

    [TestMethod]
    public void ShouldUseEveryKnownTest_WhenTheMutantIsAssessedByEveryTest()
    {
        var mutant = new Mutant { AssessingTests = TestIdentifierList.EveryTest() };

        var diagnosis = PendingMutantDiagnostics.Diagnose(mutant, new HashSet<string> { "a" }, NoNames, ["a", "b"]);

        diagnosis.MissingCount.ShouldBe(1);
        diagnosis.FirstMissingTests.ShouldBe(["b"]);
    }

    [TestMethod]
    public void ShouldSayResultsCouldNotBeMatched_WhenNoAssessingTestIsMissing()
    {
        var mutant = new Mutant { AssessingTests = new TestIdentifierList("a") };

        var diagnosis = PendingMutantDiagnostics.Diagnose(mutant, new HashSet<string> { "a" }, NoNames, []);

        diagnosis.MissingCount.ShouldBe(0);
        diagnosis.Reason.ShouldBe("Its tests ran but Stryker could not match their results");
    }

    [TestMethod]
    public void ShouldNameTestsByTheirDescription()
    {
        var description = new Mock<IFrameworkTestDescription>();
        description.SetupGet(d => d.Id).Returns("uid-1");
        description.SetupGet(d => d.Description).Returns(new TestDescription("uid-1", "Tests.Theory(1)", "file.cs"));

        var names = PendingMutantDiagnostics.BuildTestNames([description.Object]);

        names["uid-1"].ShouldBe("Tests.Theory(1)");
    }
}
