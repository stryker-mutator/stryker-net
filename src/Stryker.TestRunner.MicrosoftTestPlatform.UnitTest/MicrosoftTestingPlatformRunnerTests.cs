using Stryker.Abstractions.Options;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Stryker.Abstractions;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions.Testing;
using Stryker.TestRunner.Tests;
using Stryker.TestRunner.MicrosoftTestPlatform.Models;
using Stryker.TestRunner.Results;

namespace Stryker.TestRunner.MicrosoftTestPlatform.UnitTest;

[TestClass]
public class MicrosoftTestingPlatformRunnerTests
{
    private Dictionary<string, List<TestNode>> _testsByAssembly = null!;
    private Dictionary<string, MtpTestDescription> _testDescriptions = null!;
    private TestSet _testSet = null!;
    private object _discoveryLock = null!;
    private List<string> _tempFiles = null!;

    [TestInitialize]
    public void Initialize()
    {
        _testsByAssembly = new Dictionary<string, List<TestNode>>();
        _testDescriptions = new Dictionary<string, MtpTestDescription>();
        _testSet = new TestSet();
        _discoveryLock = new object();
        _tempFiles = [];
    }

    private MicrosoftTestingPlatformRunner CreateRunner(int id = 0) =>
        new(id, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, NullLogger.Instance);

    [TestMethod]
    public async Task DiscoverTestsAsync_ShouldReturnTrueWhenTestsAreDiscoveredAsync()
    {
        const string Assembly = "/test/discovery.dll";
        using var runner = CreateRunner();
        var client = await AddDiscoveryServerAsync(runner, Assembly);
        var node = new TestNode("id", "Test", "action", TestNodeStates.Discovered);
        client.Setup(x => x.DiscoverTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<TestNodeUpdate[], Task>, CancellationToken>((callback, _) =>
                callback([new TestNodeUpdate(node, "")]));

        var result = await runner.DiscoverTestsAsync(Assembly);

        result.ShouldBeTrue();
        runner.GetDiscoveredTests(Assembly).ShouldNotBeNull();
        runner.GetDiscoveredTests(Assembly)!.Count.ShouldBe(1);
        _testSet.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task DiscoverTestsAsync_ShouldReturnFalseWhenNoTestsAreDiscoveredAsync()
    {
        const string Assembly = "/test/discovery.dll";
        using var runner = CreateRunner();
        var client = await AddDiscoveryServerAsync(runner, Assembly);
        client.Setup(x => x.DiscoverTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<TestNodeUpdate[], Task>, CancellationToken>((callback, _) =>
                callback([]));

        var result = await runner.DiscoverTestsAsync(Assembly);

        result.ShouldBeFalse();
        runner.GetDiscoveredTests(Assembly).ShouldNotBeNull();
        runner.GetDiscoveredTests(Assembly)!.Count.ShouldBe(0);
        _testSet.Count.ShouldBe(0);
    }

    [TestMethod]
    [DataRow("rpc")]
    [DataRow("input")]
    [DataRow("cancellation")]
    public async Task DiscoverTestsAsync_ShouldPropagateFailuresWithoutCachingPartialTests(string failure)
    {
        const string assembly = "/test/discovery.dll";
        using var runner = CreateRunner();
        var client = await AddDiscoveryServerAsync(runner, assembly);
        Exception error = failure switch
        {
            "input" => new InputException("Unsupported filter."),
            "cancellation" => new OperationCanceledException(),
            _ => new InvalidOperationException("RPC connection lost.")
        };
        client.Setup(x => x.DiscoverTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<TestNodeUpdate[], Task>, CancellationToken>(async (callback, _) =>
            {
                await callback([new TestNodeUpdate(new TestNode("id", "Test", "action", TestNodeStates.Discovered), "")]);
                throw error;
            });

        if (failure == "cancellation")
        {
            var discovery = runner.DiscoverTestsAsync(assembly);
            await Should.ThrowAsync<OperationCanceledException>(() => discovery);
            discovery.IsCanceled.ShouldBeTrue();
        }
        else
        {
            var exception = await Should.ThrowAsync<InputException>(() => runner.DiscoverTestsAsync(assembly));
            if (failure == "input")
            {
                exception.ShouldBeSameAs(error);
            }
            else
            {
                exception.Message.ShouldContain(assembly);
                exception.Details.ShouldBe(error.Message);
            }
        }
        runner.GetDiscoveredTests(assembly).ShouldBeNull();
        _testSet.Count.ShouldBe(0);
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(true, 2)]
    public async Task DiscoverTestsAsync_AppliesTestCaseFilter_WhenTheTestApplicationCannot(bool supportsNativeFilter, int expectedCount)
    {
        const string Assembly = "/test/discovery.dll";
        var options = new Mock<IStrykerOptions>();
        options.SetupGet(x => x.TestCaseFilter).Returns("FullyQualifiedName~Fast");
        using var runner = new MicrosoftTestingPlatformRunner(0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock,
            NullLogger.Instance, options.Object)
        {
            SupportsNativeTestCaseFilter = _ => supportsNativeFilter
        };
        var client = await AddDiscoveryServerAsync(runner, Assembly);
        TestNodeUpdate[] discovered =
        [
            new(new TestNode("fast", "Fast", "action", TestNodeStates.Discovered, LocationType: "Tests", LocationMethod: "Fast"), ""),
            new(new TestNode("slow", "Slow", "action", TestNodeStates.Discovered, LocationType: "Tests", LocationMethod: "Slow"), "")
        ];
        client.Setup(x => x.DiscoverTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<TestNodeUpdate[], Task>, CancellationToken>((callback, _) => callback(discovered));

        (await runner.DiscoverTestsAsync(Assembly)).ShouldBeTrue();

        runner.GetDiscoveredTests(Assembly)!.Count.ShouldBe(expectedCount);
        _testSet.Count.ShouldBe(expectedCount);
    }

    [TestMethod]
    public async Task RunAssemblyTestsInternalAsync_RefusesToRunEveryTest_WhenTheFilteredTestsAreUnknown()
    {
        const string Assembly = "/test/run.dll";
        var options = new Mock<IStrykerOptions>();
        options.SetupGet(x => x.TestCaseFilter).Returns("FullyQualifiedName~Fast");
        using var runner = new MicrosoftTestingPlatformRunner(0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock,
            NullLogger.Instance, options.Object)
        {
            SupportsNativeTestCaseFilter = _ => false
        };
        var client = await AddDiscoveryServerAsync(runner, Assembly);

        var (result, timedOut) = await runner.RunAssemblyTestsInternalAsync(Assembly, testUidFilter: null);

        timedOut.ShouldBeFalse();
        result.FailingTests.IsEveryTest.ShouldBeTrue();
        client.Verify(x => x.RunTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<TestNode[]?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task RunAssemblyTestsInternalAsync_RunsNothing_WhenNoTestInTheAssemblyMatchesTheFilter()
    {
        const string Assembly = "/test/run-empty.dll";
        var options = new Mock<IStrykerOptions>();
        options.SetupGet(x => x.TestCaseFilter).Returns("FullyQualifiedName~Fast");
        using var runner = new MicrosoftTestingPlatformRunner(0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock,
            NullLogger.Instance, options.Object)
        {
            SupportsNativeTestCaseFilter = _ => false
        };
        var client = await AddDiscoveryServerAsync(runner, Assembly);
        _testsByAssembly[Assembly] = [];

        var (result, timedOut) = await runner.RunAssemblyTestsInternalAsync(Assembly, testUidFilter: null);

        timedOut.ShouldBeFalse();
        result.FailingTests.IsEmpty.ShouldBeTrue();
        result.ExecutedTests.IsEmpty.ShouldBeTrue();
        client.Verify(x => x.RunTestsAsync(It.IsAny<Func<TestNodeUpdate[], Task>>(), It.IsAny<TestNode[]?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<Mock<ITestingPlatformClient>> AddDiscoveryServerAsync(MicrosoftTestingPlatformRunner runner, string assembly)
    {
        var client = new Mock<ITestingPlatformClient>();
        client.Setup(x => x.InitializeAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        client.Setup(x => x.ExitAsync(true)).Returns(Task.CompletedTask);
        client.Setup(x => x.WaitServerProcessExitAsync()).ReturnsAsync(0);
        var process = new Mock<ITestServerProcess>();
        process.Setup(x => x.WaitForExitAsync()).Returns(new TaskCompletionSource().Task);
        var listener = new Mock<ITestServerListener>();
        listener.Setup(x => x.AcceptConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new TcpClient());
        var factory = new Mock<ITestServerConnectionFactory>();
        factory.Setup(x => x.CreateListener()).Returns((listener.Object, 12345));
        factory.Setup(x => x.StartProcess(assembly, 12345, It.IsAny<Dictionary<string, string?>>())).Returns(process.Object);
        factory.Setup(x => x.CreateClient(It.IsAny<TcpClient>(), It.IsAny<IProcessHandle>(), It.IsAny<ILogger>())).Returns(client.Object);
        var server = new AssemblyTestServer(assembly, [], NullLogger.Instance, "test-runner", connectionFactory: factory.Object);
        await server.StartAsync();
        runner._assemblyServers[assembly] = server;
        return client;
    }

    [TestMethod, Timeout(1000)]
    public async Task InitialTestAsync_CallsRunAssemblyTestsAsync_AndHandlesServerCreationFailure()
    {
        // Arrange - InitialTestAsync eventually calls RunAssemblyTestsAsync via RunAllTestsAsync
        var project = new Mock<IProjectAndTests>();
        var invalidAssembly = "/path/to/nonexistent.dll";
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { invalidAssembly });

        using var runner = CreateRunner(0);

        // Act - This will call RunAllTestsAsync -> ProcessSingleAssemblyAsync -> RunAssemblyTestsAsync
        // RunAssemblyTestsAsync will handle the exception when GetOrCreateServerAsync fails
        var result = await runner.InitialTestAsync(project.Object);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
        result.FailingTests.ShouldNotBeNull();
        result.Duration.ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_CallsRunAssemblyTestsAsync_WithNonExistentAssembly()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        var invalidAssembly = "/invalid/path/test.dll";
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { invalidAssembly });

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);
        var mutants = new List<IMutant> { mutant.Object };

        using var runner = CreateRunner(0);

        // Act - Calls RunAllTestsAsync -> ProcessSingleAssemblyAsync -> RunAssemblyTestsAsync
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert - RunAssemblyTestsAsync catches exceptions and returns TestRunResult
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
        result.Messages.ShouldNotBeNull(); // Aggregate must handle null Messages without throwing
        result.Duration.ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_HandlesExceptionPath_WhenServerCreationFails()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/nonexistent.dll" });

        using var runner = CreateRunner(0);

        // Act - This exercises the exception handling in RunAssemblyTestsAsync
        var result = await runner.InitialTestAsync(project.Object);

        // Assert - RunAssemblyTestsAsync returns TestRunResult(false, ex.Message) on exception
        result.ShouldNotBeNull();
        var testRunResult = result as Stryker.TestRunner.Results.TestRunResult;
        testRunResult.ShouldNotBeNull();
        testRunResult.FailingTests.ShouldNotBeNull();
        testRunResult.Messages.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    [DataRow("assembly-a.dll")]
    [DataRow("assembly-b.dll")]
    [DataRow("Some/Path/To/Assembly.dll")]
    public void GetDiscoveredTests_ReturnsNull_WhenAssemblyNotRegistered(string assembly)
    {
        using var runner = CreateRunner();

        var result = runner.GetDiscoveredTests(assembly);

        result.ShouldBeNull();
    }

    [TestMethod, Timeout(1000)]
    public void GetDiscoveredTests_ReturnsTests_WhenAssemblyIsRegistered()
    {
        var tests = new List<TestNode>
        {
            new("uid-1", "Test1", "test", "passed"),
            new("uid-2", "Test2", "test", "failed")
        };
        _testsByAssembly["my-assembly.dll"] = tests;

        using var runner = CreateRunner();

        var result = runner.GetDiscoveredTests("my-assembly.dll");

        result.ShouldNotBeNull();
        result.Count.ShouldBe(2);
        result[0].Uid.ShouldBe("uid-1");
        result[1].Uid.ShouldBe("uid-2");
    }

    [TestMethod, Timeout(1000)]
    public void GetDiscoveredTests_ReturnsEmptyList_WhenAssemblyHasNoTests()
    {
        _testsByAssembly["empty.dll"] = [];

        using var runner = CreateRunner();

        var result = runner.GetDiscoveredTests("empty.dll");

        result.ShouldNotBeNull();
        result.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_ShouldNotAccumulate_WhenCalledMultipleTimes()
    {
        // Regression: RegisterInitialTestResult was called on every test run,
        // causing InitialRunTime to grow unboundedly and inflating the timeout.
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var discoveredTests = new List<TestNode> { test1 };

        var desc = new MtpTestDescription(test1);
        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        // Simulate a second run registering again (the bug)
        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        _testDescriptions["uid-1"] = desc;

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(500);

        using var runner = CreateRunner();
        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll");

        // The estimated time should be 100ms (first registration only), not 200ms
        capturedEstimate.ShouldBe(100);
    }

    [TestMethod, Timeout(1000)]
    public void RegisterInitialTestResult_ShouldNotInflateRunTime_WhenCalledMultipleTimes()
    {
        // Regression: RegisterInitialTestResult was called on every mutation run,
        // causing InitialRunTime to grow unboundedly and inflating the timeout.
        var testNode = new TestNode("uid-1", "Test1", "test", "passed");
        var desc = new MtpTestDescription(testNode);

        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));

        // Should stay at the first registered value, not accumulate
        desc.InitialRunTime.TotalMilliseconds.ShouldBe(100);
    }

    [TestMethod, Timeout(1000)]
    [DataRow(100, 500, 500)]
    [DataRow(0, 500, 500)]
    [DataRow(250, 1000, 1000)]
    public void CalculateAssemblyTimeout_ReturnsExpectedTimeout(
        int initialRunTimeMs, int calculatorReturns, int expectedMs)
    {
        var testNode = new TestNode("uid-1", "Test1", "test", "passed");
        var discoveredTests = new List<TestNode> { testNode };

        var desc = new MtpTestDescription(testNode);
        desc.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(initialRunTimeMs)));
        _testDescriptions["uid-1"] = desc;

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Returns(calculatorReturns);

        using var runner = CreateRunner();

        var result = runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll");

        result.ShouldNotBeNull();
        result.Value.TotalMilliseconds.ShouldBe(expectedMs);
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_SumsMultipleTestDurations()
    {
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var test2 = new TestNode("uid-2", "Test2", "test", "passed");
        var discoveredTests = new List<TestNode> { test1, test2 };

        var desc1 = new MtpTestDescription(test1);
        desc1.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        _testDescriptions["uid-1"] = desc1;

        var desc2 = new MtpTestDescription(test2);
        desc2.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(200)));
        _testDescriptions["uid-2"] = desc2;

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(999);

        using var runner = CreateRunner();

        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll");

        capturedEstimate.ShouldBe(300);
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_SkipsTestsWithoutDescription()
    {
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var testWithoutDesc = new TestNode("uid-unknown", "Unknown", "test", "passed");
        var discoveredTests = new List<TestNode> { test1, testWithoutDesc };

        var desc1 = new MtpTestDescription(test1);
        desc1.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(150)));
        _testDescriptions["uid-1"] = desc1;

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(777);

        using var runner = CreateRunner();

        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll");

        capturedEstimate.ShouldBe(150);
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_UsesOnlyTheTestsCoveringTheMutant()
    {
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var test2 = new TestNode("uid-2", "Test2", "test", "passed");
        var discoveredTests = new List<TestNode> { test1, test2 };

        var desc1 = new MtpTestDescription(test1);
        desc1.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        _testDescriptions["uid-1"] = desc1;

        var desc2 = new MtpTestDescription(test2);
        desc2.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(200)));
        _testDescriptions["uid-2"] = desc2;

        // Mutant is only covered by test1, so only its 100ms should be used, not the full 300ms.
        var mutant = new Mock<IMutant>();
        mutant.SetupGet(m => m.AssessingTests).Returns(new TestIdentifierList("uid-1"));

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(999);

        using var runner = CreateRunner();

        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll", new[] { mutant.Object });

        capturedEstimate.ShouldBe(100);
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_UsesUnionOfTestsCoveringGroupedMutants()
    {
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var test2 = new TestNode("uid-2", "Test2", "test", "passed");
        var test3 = new TestNode("uid-3", "Test3", "test", "passed");
        var discoveredTests = new List<TestNode> { test1, test2, test3 };

        var desc1 = new MtpTestDescription(test1);
        desc1.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        _testDescriptions["uid-1"] = desc1;

        var desc2 = new MtpTestDescription(test2);
        desc2.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(200)));
        _testDescriptions["uid-2"] = desc2;

        var desc3 = new MtpTestDescription(test3);
        desc3.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(400)));
        _testDescriptions["uid-3"] = desc3;

        // Two grouped mutants with disjoint covering tests. The run executes the union of their
        // covering tests (uid-1 + uid-2 = 300ms), not the uncovered uid-3.
        var mutant1 = new Mock<IMutant>();
        mutant1.SetupGet(m => m.AssessingTests).Returns(new TestIdentifierList("uid-1"));
        var mutant2 = new Mock<IMutant>();
        mutant2.SetupGet(m => m.AssessingTests).Returns(new TestIdentifierList("uid-2"));

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(999);

        using var runner = CreateRunner();

        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll",
            new[] { mutant1.Object, mutant2.Object });

        capturedEstimate.ShouldBe(300);
    }

    [TestMethod, Timeout(1000)]
    public void CalculateAssemblyTimeout_FallsBackToFullRun_WhenMutantAssessesEveryTest()
    {
        var test1 = new TestNode("uid-1", "Test1", "test", "passed");
        var test2 = new TestNode("uid-2", "Test2", "test", "passed");
        var discoveredTests = new List<TestNode> { test1, test2 };

        var desc1 = new MtpTestDescription(test1);
        desc1.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(100)));
        _testDescriptions["uid-1"] = desc1;

        var desc2 = new MtpTestDescription(test2);
        desc2.RegisterInitialTestResult(new MtpTestResult(TimeSpan.FromMilliseconds(200)));
        _testDescriptions["uid-2"] = desc2;

        var mutant = new Mock<IMutant>();
        mutant.SetupGet(m => m.AssessingTests).Returns(TestIdentifierList.EveryTest());

        int capturedEstimate = -1;
        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>()))
            .Callback<int>(ms => capturedEstimate = ms)
            .Returns(999);

        using var runner = CreateRunner();

        runner.CalculateAssemblyTimeout(discoveredTests, timeoutCalc.Object, "test.dll", new[] { mutant.Object });

        capturedEstimate.ShouldBe(300);
    }

    [TestMethod, Timeout(1000)]
    public async Task HandleAssemblyTimeoutAsync_AddsAllTestUidsToTimedOutList()
    {
        var tests = new List<TestNode>
        {
            new("uid-1", "Test1", "test", "passed"),
            new("uid-2", "Test2", "test", "passed"),
            new("uid-3", "Test3", "test", "passed")
        };
        var timedOutTests = new List<string>();

        using var runner = CreateRunner();

        await runner.HandleAssemblyTimeoutAsync("some-assembly.dll", tests, timedOutTests);

        timedOutTests.ShouldBe(["uid-1", "uid-2", "uid-3"]);
    }

    [TestMethod, Timeout(1000)]
    public async Task HandleAssemblyTimeoutAsync_AppendsToExistingTimedOutList()
    {
        var tests = new List<TestNode> { new("uid-new", "NewTest", "test", "passed") };
        var timedOutTests = new List<string> { "uid-existing" };

        using var runner = CreateRunner();
        await runner.HandleAssemblyTimeoutAsync("assembly.dll", tests, timedOutTests);

        timedOutTests.Count.ShouldBe(2);
        timedOutTests.ShouldContain("uid-existing");
        timedOutTests.ShouldContain("uid-new");
    }

    [TestMethod, Timeout(1000)]
    public async Task HandleAssemblyTimeoutAsync_HandlesEmptyTestList()
    {
        var tests = new List<TestNode>();
        var timedOutTests = new List<string>();

        using var runner = CreateRunner();

        await runner.HandleAssemblyTimeoutAsync("assembly.dll", tests, timedOutTests);

        timedOutTests.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsInternalAsync_ReturnsFailedResult_WhenServerCreationFails()
    {
        using var runner = CreateRunner();

        var (result, timedOut) = await runner.RunAssemblyTestsInternalAsync("/nonexistent/assembly.dll", null, null);

        timedOut.ShouldBeFalse();
        result.ShouldNotBeNull();
        result.ResultMessage.ShouldNotBeNullOrEmpty();
    }

    [TestMethod, Timeout(1000)]
    [DataRow("/path/a.dll")]
    [DataRow("/another/path/b.dll")]
    public async Task RunAssemblyTestsInternalAsync_CatchesException_AndReturnsResult(string assembly)
    {
        using var runner = CreateRunner();

        var (result, timedOut) = await runner.RunAssemblyTestsInternalAsync(assembly, null, null);

        timedOut.ShouldBeFalse();
        result.ShouldBeOfType<TestRunResult>();
        result.Duration.ShouldBe(TimeSpan.Zero);
    }

    [TestMethod, Timeout(5000)]
    public async Task RunAssemblyTestsInternalAsync_WithTimeout_StillReturnsResult_WhenServerFails()
    {
        using var runner = CreateRunner();
        var timeout = TimeSpan.FromMilliseconds(100);

        var (result, timedOut) = await runner.RunAssemblyTestsInternalAsync("/nonexistent.dll", null, timeout)!;

        timedOut.ShouldBeFalse();
        result.ShouldNotBeNull();
        result.FailingTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_WithTimeout_DoesNotHangOnRealAssembly()
    {
        // Arrange - This test ensures we don't try to start real servers that would hang
        var fakeAssemblyPath = "/path/to/fake/test.dll";
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { fakeAssemblyPath });

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);
        var mutants = new List<IMutant> { mutant.Object };

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(1);

        // Add discovered tests
        var testNode = new TestNode("test1", "TestMethod1", "passed", "passed");
        _testsByAssembly[fakeAssemblyPath] = new List<TestNode> { testNode };
        _testDescriptions["test1"] = new MtpTestDescription(testNode);

        using var runner = CreateRunner(0);

        // Act - Should complete quickly without hanging, even though we have a timeout calculator
        var result = await runner.TestMultipleMutantsAsync(project.Object, timeoutCalc.Object, mutants, null);

        // Assert - The test completes without hanging (file doesn't exist so returns early)
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_RegistersTestResults_InTestDescriptions()
    {
        // Arrange
        var testNode = new TestNode("test1", "TestMethod1", "passed", "passed");
        var mtpTestDesc = new MtpTestDescription(testNode);
        _testDescriptions["test1"] = mtpTestDesc;

        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/nonexistent/assembly.dll" });

        using var runner = CreateRunner(0);

        // Act
        var result = await runner.InitialTestAsync(project.Object);

        // Assert - Test descriptions should still be in the dictionary
        _testDescriptions.ShouldContainKey("test1");
        result.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_CalculatesDuration()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/nonexistent.dll" });

        using var runner = CreateRunner(0);

        // Act
        var startTime = DateTime.UtcNow;
        var result = await runner.InitialTestAsync(project.Object);
        var endTime = DateTime.UtcNow;

        // Assert - Duration should be calculated
        result.ShouldNotBeNull();
        result.Duration.ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
        result.Duration.ShouldBeLessThan(endTime - startTime + TimeSpan.FromSeconds(2));
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_WithMultipleMutants_UsesNegativeOneMutantId()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/test.dll" });

        var mutant1 = new Mock<IMutant>();
        mutant1.Setup(x => x.Id).Returns(1);
        var mutant2 = new Mock<IMutant>();
        mutant2.Setup(x => x.Id).Returns(2);
        var mutants = new List<IMutant> { mutant1.Object, mutant2.Object };

        using var runner = CreateRunner(0);

        // Act - With multiple mutants, mutantId should be -1 (no mutation)
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_WithSingleMutant_UsesMutantId()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/test.dll" });

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(42);
        var mutants = new List<IMutant> { mutant.Object };

        using var runner = CreateRunner(0);

        // Act - With single mutant, that mutant's ID should be used
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAssemblyTestsAsync_IncludesResultMessage_OnError()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/invalid/assembly.dll" });

        using var runner = CreateRunner(0);

        // Act
        var result = await runner.InitialTestAsync(project.Object);

        // Assert - Result message should be included on error
        result.ShouldNotBeNull();
        result.ResultMessage.ShouldNotBeNull();
    }

    // --- BuildTestUidFilter tests ---
    //
    // Coverage-based optimisation is only worth anything if the MTP runner actually restricts
    // execution to a mutant's AssessingTests. These call the internal static builder directly
    // to verify the filter predicate in isolation, without needing a live test host.

    private static Func<TestNode, bool>? InvokeBuildTestUidFilter(IReadOnlyList<IMutant>? mutants) =>
        MicrosoftTestingPlatformRunner.BuildTestUidFilter(mutants);

    private static Mock<IMutant> MockMutant(int id, ITestIdentifierSet assessingTests)
    {
        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(id);
        mutant.Setup(x => x.AssessingTests).Returns(assessingTests);
        return mutant;
    }

    [TestMethod]
    public void BuildTestUidFilter_ReturnsNull_WhenMutantsIsNullOrEmpty()
    {
        InvokeBuildTestUidFilter(null).ShouldBeNull();
        InvokeBuildTestUidFilter(Array.Empty<IMutant>()).ShouldBeNull();
    }

    [TestMethod]
    public void BuildTestUidFilter_ReturnsNull_WhenAnyMutantNeedsEveryTest()
    {
        var mutants = new IMutant[]
        {
            MockMutant(1, new TestIdentifierList(new[] { "test-1" })).Object,
            MockMutant(2, TestIdentifierList.EveryTest()).Object
        };

        InvokeBuildTestUidFilter(mutants).ShouldBeNull();
    }

    [TestMethod]
    public void BuildTestUidFilter_ReturnsNull_WhenAssessingTestsIsMissing()
    {
        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);
        // AssessingTests left unconfigured (null) - defensive fallback must run every test.

        InvokeBuildTestUidFilter(new[] { mutant.Object }).ShouldBeNull();
    }

    [TestMethod]
    public void BuildTestUidFilter_RestrictsToAssessingTests_ForSingleMutant()
    {
        var mutant = MockMutant(1, new TestIdentifierList(new[] { "test-1", "test-2" }));

        var filter = InvokeBuildTestUidFilter(new[] { mutant.Object });

        filter.ShouldNotBeNull();
        filter!(new TestNode("test-1", "Test1", "test", "discovered")).ShouldBeTrue();
        filter(new TestNode("test-2", "Test2", "test", "discovered")).ShouldBeTrue();
        filter(new TestNode("test-3", "Test3", "test", "discovered")).ShouldBeFalse();
    }

    [TestMethod]
    public void BuildTestUidFilter_UnionsAssessingTests_AcrossGroupedMutants()
    {
        var mutants = new IMutant[]
        {
            MockMutant(1, new TestIdentifierList(new[] { "test-1" })).Object,
            MockMutant(2, new TestIdentifierList(new[] { "test-2" })).Object
        };

        var filter = InvokeBuildTestUidFilter(mutants);

        filter.ShouldNotBeNull();
        filter!(new TestNode("test-1", "Test1", "test", "discovered")).ShouldBeTrue();
        filter(new TestNode("test-2", "Test2", "test", "discovered")).ShouldBeTrue();
        filter(new TestNode("test-3", "Test3", "test", "discovered")).ShouldBeFalse();
    }

    // --- BuildTestRunResult / execution-state attribution tests ---
    //
    // Regression coverage for the MTP false-negative kill attribution bug:
    // Microsoft Testing Platform emits seven execution states. The original
    // adapter treated only "failed" as a test failure, so tests that ended in
    // "error" (e.g. NSubstitute's ReceivedCallsException routed through
    // TUnit's ErrorTestNode path), "timed-out" or "cancelled" were silently
    // dropped and their mutants were reported as Survived.

    private static TestNodeUpdate Update(string uid, string state) =>
        new(new TestNode(uid, uid, "test", state), ParentUid: "root");

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_UsesEachTestDurationForItsTimeout()
    {
        var slow = new TestNode("slow", "slow", "test", TestNodeStates.Passed, DurationMilliseconds: 31_000);
        var fast = new TestNode("fast", "fast", "test", TestNodeStates.Passed, DurationMilliseconds: 1);
        _testDescriptions[slow.Uid] = new MtpTestDescription(slow);
        _testDescriptions[fast.Uid] = new MtpTestDescription(fast);
        using var runner = CreateRunner();

        runner.BuildTestRunResult(
            [new TestNodeUpdate(slow, "root"), new TestNodeUpdate(fast, "root")],
            totalDiscoveredTests: 2,
            duration: TimeSpan.FromSeconds(32));

        _testDescriptions[slow.Uid].InitialRunTime.ShouldBe(TimeSpan.FromSeconds(31));
        _testDescriptions[fast.Uid].InitialRunTime.ShouldBe(TimeSpan.FromMilliseconds(1));
        runner.CalculateSingleTestTimeout(slow).ShouldBe(TimeSpan.FromSeconds(46.5));
    }

    [TestMethod, Timeout(1000)]
    [DataRow(null, 500d)]
    [DataRow(-1d, 500d)]
    [DataRow(double.NaN, 500d)]
    [DataRow(double.PositiveInfinity, 500d)]
    [DataRow(0d, 0d)]
    public void BuildTestRunResult_FallsBackToTheAverage_WhenTheReportedDurationIsMissingOrInvalid(double? reported, double expectedMilliseconds)
    {
        var test = new TestNode("test", "test", "test", TestNodeStates.Passed, DurationMilliseconds: reported);
        var other = new TestNode("other", "other", "test", TestNodeStates.Passed);
        _testDescriptions[test.Uid] = new MtpTestDescription(test);
        _testDescriptions[other.Uid] = new MtpTestDescription(other);
        using var runner = CreateRunner();

        runner.BuildTestRunResult(
            [new TestNodeUpdate(test, "root"), new TestNodeUpdate(other, "root")],
            totalDiscoveredTests: 2,
            duration: TimeSpan.FromSeconds(1));

        _testDescriptions[test.Uid].InitialRunTime.ShouldBe(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_FailedState_IsReportedAsFailing()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.Failed)],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.FailingTests.GetIdentifiers().ShouldBe(["t1"]);
        result.TimedOutTests.IsEmpty.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_ErrorState_IsReportedAsFailing()
    {
        // The regression: a non-assertion exception (e.g. NSubstitute's
        // ReceivedCallsException) is routed by TUnit through ErrorTestNode,
        // which serialises as "error" on the wire. Before the fix this was
        // silently dropped and the mutant was reported as Survived.
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.Error)],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.FailingTests.GetIdentifiers().ShouldBe(["t1"]);
        result.TimedOutTests.IsEmpty.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_TimedOutState_IsReportedAsTimedOut_NotFailing()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.TimedOut)],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.TimedOutTests.GetIdentifiers().ShouldBe(["t1"]);
        result.FailingTests.IsEmpty.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_CancelledState_IsReportedAsFailing()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.Cancelled)],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.FailingTests.GetIdentifiers().ShouldBe(["t1"]);
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_PassedAndSkippedStates_AreNeitherFailingNorTimedOut()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.Passed), Update("t2", TestNodeStates.Skipped)],
            totalDiscoveredTests: 2,
            duration: TimeSpan.FromMilliseconds(10));

        result.FailingTests.IsEmpty.ShouldBeTrue();
        result.TimedOutTests.IsEmpty.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_InProgressAndDiscoveredStates_AreExcludedFromExecutedTests()
    {
        // "in-progress" = still running, "discovered" = pre-run: neither counts
        // as an executed test.
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [
                Update("t1", TestNodeStates.Passed),
                Update("t2", TestNodeStates.InProgress),
                Update("t3", TestNodeStates.Discovered),
            ],
            totalDiscoveredTests: 3,
            duration: TimeSpan.FromMilliseconds(10));

        result.ExecutedTests.GetIdentifiers().ShouldBe(["t1"]);
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_AllKnownStates_MapToExpectedBuckets()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [
                Update("passed",    TestNodeStates.Passed),
                Update("skipped",   TestNodeStates.Skipped),
                Update("failed",    TestNodeStates.Failed),
                Update("error",     TestNodeStates.Error),
                Update("timed-out", TestNodeStates.TimedOut),
                Update("cancelled", TestNodeStates.Cancelled),
                Update("in-prog",   TestNodeStates.InProgress),
                Update("disc",      TestNodeStates.Discovered),
            ],
            totalDiscoveredTests: 8,
            duration: TimeSpan.FromMilliseconds(10));

        result.FailingTests.GetIdentifiers().ShouldBe(["failed", "error", "cancelled"], ignoreOrder: true);
        result.TimedOutTests.GetIdentifiers().ShouldBe(["timed-out"]);
        result.ExecutedTests.GetIdentifiers()
            .ShouldBe(["passed", "skipped", "failed", "error", "timed-out", "cancelled"], ignoreOrder: true);
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_WarnsOnce_ForAnUnexpectedTest()
    {
        var logger = new Mock<ILogger>();
        using var runner = new MicrosoftTestingPlatformRunner(0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, logger.Object);
        var known = new TestNode("known", "known", "test", TestNodeStates.Passed);
        _testDescriptions["known"] = new MtpTestDescription(known);
        TestNodeUpdate[] updates = [new(known, "root"), Update("unexpected", TestNodeStates.Passed)];

        runner.BuildTestRunResult(updates, totalDiscoveredTests: 2, duration: TimeSpan.FromMilliseconds(10));
        runner.BuildTestRunResult(updates, totalDiscoveredTests: 2, duration: TimeSpan.FromMilliseconds(10));

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("unexpected test case (unexpected)")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_DoesNotWarn_WhenEveryTestWasDiscovered()
    {
        var logger = new Mock<ILogger>();
        using var runner = new MicrosoftTestingPlatformRunner(0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, logger.Object);
        var known = new TestNode("known", "known", "test", TestNodeStates.Passed);
        _testDescriptions["known"] = new MtpTestDescription(known);

        runner.BuildTestRunResult([new TestNodeUpdate(known, "root")], totalDiscoveredTests: 1, duration: TimeSpan.FromMilliseconds(10));

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_ExecutedTests_CollapsesToEveryTest_WhenAllFinished()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("t1", TestNodeStates.Passed), Update("t2", TestNodeStates.Failed)],
            totalDiscoveredTests: 2,
            duration: TimeSpan.FromMilliseconds(10));

        // When every discovered test finished, ExecutedTests is the sentinel
        // "every test" (IsEveryTest == true). Downstream Mutant.AnalyzeTestRun
        // uses this sentinel to mark mutants as Survived when they weren't
        // covered.
        result.ExecutedTests.IsEveryTest.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_ErrorMessages_IncludeErrorAndTimedOutAndCancelledStates()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [
                Update("passed",    TestNodeStates.Passed),
                Update("failed",    TestNodeStates.Failed),
                Update("error",     TestNodeStates.Error),
                Update("timed-out", TestNodeStates.TimedOut),
                Update("cancelled", TestNodeStates.Cancelled),
            ],
            totalDiscoveredTests: 5,
            duration: TimeSpan.FromMilliseconds(10));

        // The free-form error message surfaces every non-passing state so users
        // can tell why the mutant was killed.
        result.ResultMessage.ShouldContain("failed");
        result.ResultMessage.ShouldContain("error");
        result.ResultMessage.ShouldContain("timed-out");
        result.ResultMessage.ShouldContain("cancelled");
        result.ResultMessage.ShouldNotContain("passed");
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_ErrorMessages_IncludeTheFailureMessageAndStackTrace()
    {
        using var runner = CreateRunner();
        var failed = new TestNode(
            "failed",
            "MyTest",
            "test",
            TestNodeStates.Failed,
            ErrorMessage: "Expected 1 but was 2",
            ErrorStackTrace: "   at Tests.MyTest() in Tests.cs:line 42");

        var result = runner.BuildTestRunResult(
            [new TestNodeUpdate(failed, ParentUid: "root")],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.ResultMessage.ShouldBe(string.Join(
            Environment.NewLine,
            "MyTest",
            "",
            "State: failed",
            "Expected 1 but was 2",
            "   at Tests.MyTest() in Tests.cs:line 42"));
    }

    [TestMethod, Timeout(1000)]
    public void BuildTestRunResult_ErrorMessages_WithoutFailureDetails_KeepTheNameAndState()
    {
        using var runner = CreateRunner();

        var result = runner.BuildTestRunResult(
            [Update("failed", TestNodeStates.Failed)],
            totalDiscoveredTests: 1,
            duration: TimeSpan.FromMilliseconds(10));

        result.ResultMessage.ShouldBe($"failed{Environment.NewLine}{Environment.NewLine}State: failed");
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAllTestsAsync_CrashedAssembly_ReportsRuntimeError()
    {
        // Regression: a crashed test host makes an assembly run return the failure sentinel
        // (TestRunResult(false) => FailingTests == EveryTest). The accumulator must NOT fold that
        // into "every test ran, none failed" (EveryTest.GetIdentifiers() is empty), which would
        // mark otherwise-untested mutants as Survived. Instead it surfaces a runtime error so the
        // mutants are classified as RuntimeError (excluded from the score) by the executor.
        const string assembly = "/path/to/tests.dll";
        var discovered = new List<TestNode>
        {
            new("uid-1", "Test1", "test", "passed"),
            new("uid-2", "Test2", "test", "passed"),
        };

        using var runner = new CrashingAssemblyRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, discovered);

        var mutant = new Mock<IMutant>();
        mutant.Setup(m => m.Id).Returns(1);

        ITestIdentifiers? capturedFailed = null;
        ITestIdentifiers? capturedRan = null;
        bool Update(IReadOnlyList<IMutant> _, ITestIdentifiers failed, ITestIdentifiers ran, ITestIdentifiers __)
        {
            capturedFailed = failed;
            capturedRan = ran;
            return true;
        }

        var result = await runner.RunAllTestsAsync(
            new[] { assembly }, mutantId: 1, mutants: new[] { mutant.Object }, update: Update);

        result.SessionHadRuntimeIssue.ShouldBeTrue();             // signals the host crash to the executor
        result.SessionTimedOut.ShouldBeFalse();
        capturedRan.ShouldNotBeNull();
        capturedRan!.IsEveryTest.ShouldBeFalse();              // would be true (=> Survived) before the fix
        capturedFailed.ShouldNotBeNull();
        capturedFailed!.GetIdentifiers().ShouldBeEmpty();
        result.ResultMessage.ShouldContain("crash");           // failure reason is surfaced, not swallowed
    }

    /// <summary>
    /// Simulates an assembly whose test host crashes: <see cref="RunAssemblyTestsAsync"/> returns the
    /// failure sentinel produced by the real exception path, without starting any server process.
    /// </summary>
    private sealed class CrashingAssemblyRunner : MicrosoftTestingPlatformRunner
    {
        private readonly List<TestNode> _discovered;

        public CrashingAssemblyRunner(
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            List<TestNode> discovered)
            : base(0, testsByAssembly, testDescriptions, testSet, discoveryLock, NullLogger.Instance)
            => _discovered = discovered;

        internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
            string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
            => Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>(
                (new TestRunResult(false, "simulated test host crash"), false, _discovered));
    }

    // --- Multi-assembly test-filter tests ---
    //
    // Regression coverage for the two bugs that made the MTPSolution integration run report its two
    // genuinely surviving mutants as RuntimeError and Pending. Both need more than one test assembly
    // to show up, which is why the single-project MTP scenarios never caught them.

    [TestMethod, Timeout(5000)]
    public async Task RunAssemblyTestsAsync_SkipsAssembly_WhenFilterMatchesNoTest()
    {
        // Regression: with coverage-based filtering, an assembly whose tests are all filtered out used
        // to be handed a run request with an empty test list. Frameworks disagree on what that means -
        // xUnit runs the whole assembly, NUnit's VSTest bridge throws on the empty filter it derives
        // ("Empty parenthesis ( )") and tears down the RPC connection, which reads as a crashed host
        // and mislabels the mutant RuntimeError. Nothing may be sent for such an assembly at all.
        var assembly = CreateTempAssemblyFile();
        _testsByAssembly[assembly] =
        [
            new TestNode("uid-1", "Test1", "test", "discovered"),
            new TestNode("uid-2", "Test2", "test", "discovered"),
        ];

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(1000);

        using var runner = CreateRunner(0);

        var (result, timedOut, discovered) = await runner.RunAssemblyTestsAsync(
            assembly, timeoutCalc.Object, testUidFilter: _ => false);

        // The sentinel the accumulator ignores completely: no result to aggregate, and no discovered
        // count either - the assembly must not weigh on the executed-vs-discovered comparison.
        result.ShouldBeNull();
        timedOut.ShouldBeFalse();
        discovered.ShouldBeNull();

        // Proof the assembly was abandoned before any run was prepared: the skip happens ahead of the
        // timeout calculation, which is the last thing to run before a server is asked for.
        timeoutCalc.Verify(x => x.CalculateTimeoutValue(It.IsAny<int>()), Times.Never());
    }

    [TestMethod, Timeout(30000)]
    public async Task RunAssemblyTestsAsync_RunsAssembly_WhenFilterMatchesAtLeastOneTest()
    {
        // Guards the test above against an implementation that skips unconditionally: as soon as one
        // test matches, the assembly is prepared for a run (the server start then fails, since the
        // temp file is not a real test assembly - that part is not what is under test here).
        var assembly = CreateTempAssemblyFile();
        _testsByAssembly[assembly] =
        [
            new TestNode("uid-1", "Test1", "test", "discovered"),
            new TestNode("uid-2", "Test2", "test", "discovered"),
        ];

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(1000);

        using var runner = CreateRunner(0);

        var (_, _, discovered) = await runner.RunAssemblyTestsAsync(
            assembly, timeoutCalc.Object, testUidFilter: node => node.Uid == "uid-1");

        discovered.ShouldNotBeNull();                                                  // not the skip sentinel
        timeoutCalc.Verify(x => x.CalculateTimeoutValue(It.IsAny<int>()), Times.Once());
    }

    [TestMethod, Timeout(1000)]
    public async Task RunAllTestsAsync_KeepsTestIdentities_WhenAnAssemblyRanEveryTest()
    {
        // Regression: "every test ran" is scoped to a single assembly, but the ran set is aggregated
        // across all of them. The accumulator used to only count those runs, dropping which tests they
        // were. With a filter active the aggregate count then stays below the total discovered count,
        // so the aggregate could not collapse back to EveryTest either - leaving a ran set that did not
        // contain the mutant's assessing tests, so AnalyzeTestRun fell through every branch and the
        // mutant stayed Pending ("Stryker failed to test 1 mutant(s)") instead of Survived.
        const string fullyRunAssembly = "/path/to/fully-run.dll";   // 2 of 2 tests ran => EveryTest
        const string partiallyRunAssembly = "/path/to/partial.dll"; // 1 of 2 tests ran => explicit list

        var perAssembly = new Dictionary<string, (TestRunResult Result, List<TestNode> Discovered)>
        {
            [fullyRunAssembly] = (
                BuildResult(TestIdentifierList.EveryTest()),
                [new TestNode("full-1", "Test1", "test", "passed"), new TestNode("full-2", "Test2", "test", "passed")]),
            [partiallyRunAssembly] = (
                BuildResult(new TestIdentifierList(new[] { "partial-1" })),
                [new TestNode("partial-1", "Test1", "test", "passed"), new TestNode("partial-2", "Test2", "test", "discovered")]),
        };

        using var runner = new StubbedAssemblyRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, perAssembly);

        var mutant = MockMutant(1, new TestIdentifierList(new[] { "full-1", "full-2", "partial-1" }));

        ITestIdentifiers? capturedRan = null;
        bool Update(IReadOnlyList<IMutant> _, ITestIdentifiers __, ITestIdentifiers ran, ITestIdentifiers ___)
        {
            capturedRan = ran;
            return true;
        }

        await runner.RunAllTestsAsync(
            [fullyRunAssembly, partiallyRunAssembly], mutantId: 1, mutants: [mutant.Object], update: Update);

        capturedRan.ShouldNotBeNull();
        capturedRan!.IsEveryTest.ShouldBeFalse();   // 3 of 4 discovered ran, so no blanket shortcut
        capturedRan.GetIdentifiers().ShouldBe(["full-1", "full-2", "partial-1"], ignoreOrder: true);

        // The check Mutant.AnalyzeTestRun makes to reach Survived; false before the fix, because only
        // the partially-run assembly contributed identifiers.
        mutant.Object.AssessingTests.IsIncludedIn(capturedRan).ShouldBeTrue();
    }

    private static Mock<IProjectAndTests> ProjectWith(params string[] assemblies)
    {
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(assemblies);
        return project;
    }

    private static async Task<ITestIdentifiers> RanTestsOfSessionAsync(
        MicrosoftTestingPlatformRunner runner, IProjectAndTests project, IMutant mutant)
    {
        ITestIdentifiers? ran = null;
        await runner.TestMultipleMutantsAsync(project, null, [mutant], (_, _, executed, _) =>
        {
            ran = executed;
            return true;
        });
        ran.ShouldNotBeNull();
        return ran!;
    }

    [TestMethod, Timeout(1000)]
    public async Task ExcludeExplicitTestsNotRunInInitialRun_LetsAnEveryTestMutantBeAssessed_WhenAnExplicitTestNeverRan()
    {
        // NUnit [Explicit] under MTP: discovered with an Explicit trait, but neither run nor reported when
        // requested alongside other tests. The executed count then stays one below the discovered count in
        // every session, so the ran set never collapsed to EveryTest and a static mutant stayed Pending.
        const string assembly = "/path/to/tests.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, assembly, ["t1", "t2", "explicit"], ["explicit"]);
        using var runner = new ReportingSubsetRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, new HashSet<string> { "t1", "t2" });
        var project = ProjectWith(assembly);
        var staticMutant = MockMutant(1, TestIdentifierList.EveryTest());

        var initialRun = await runner.InitialTestAsync(project.Object);
        (await RanTestsOfSessionAsync(runner, project.Object, staticMutant.Object)).IsEveryTest.ShouldBeFalse();

        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], initialRun);

        (await RanTestsOfSessionAsync(runner, project.Object, staticMutant.Object)).IsEveryTest.ShouldBeTrue();
        runner.GetDiscoveredTests(assembly)!.Select(t => t.Uid).ShouldBe(["t1", "t2"]);
        _testDescriptions.Keys.ShouldBe(["t1", "t2"], ignoreOrder: true);
        _testSet.Count.ShouldBe(2);
    }

    [TestMethod, Timeout(1000)]
    public async Task ExcludeExplicitTestsNotRunInInitialRun_KeepsATestThatIsNotExplicit_WhenItReportedNoResult()
    {
        // A missing result for a test that is not explicit (a dropped result, a test ID that changes between
        // hosts) is not explained by explicit filtering: the test stays, so the mutant stays visibly Pending.
        const string assembly = "/path/to/tests.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, assembly, ["t1", "t2", "silent"]);
        using var runner = new ReportingSubsetRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, new HashSet<string> { "t1", "t2" });
        var project = ProjectWith(assembly);
        var discoveredBefore = runner.GetDiscoveredTests(assembly);

        var initialRun = await runner.InitialTestAsync(project.Object);
        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], initialRun);

        runner.GetDiscoveredTests(assembly).ShouldBeSameAs(discoveredBefore);
        _testSet.Count.ShouldBe(3);
        (await RanTestsOfSessionAsync(runner, project.Object, MockMutant(1, TestIdentifierList.EveryTest()).Object))
            .IsEveryTest.ShouldBeFalse();
    }

    [TestMethod, Timeout(1000)]
    public async Task ExcludeExplicitTestsNotRunInInitialRun_KeepsAnExplicitTestThatRan()
    {
        // An explicit test that reported a result was selected on purpose (e.g. by test-case-filter): keep it.
        const string assembly = "/path/to/tests.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, assembly, ["t1", "explicit", "other-explicit"], ["explicit", "other-explicit"]);
        using var runner = new ReportingSubsetRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, new HashSet<string> { "t1", "explicit" });
        var project = ProjectWith(assembly);

        var initialRun = await runner.InitialTestAsync(project.Object);
        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], initialRun);

        runner.GetDiscoveredTests(assembly)!.Select(t => t.Uid).ShouldBe(["t1", "explicit"]);
        _testSet.Count.ShouldBe(2);
    }

    [TestMethod, Timeout(1000)]
    public async Task ExcludeExplicitTestsNotRunInInitialRun_KeepsEveryTest_WhenEveryDiscoveredTestRan()
    {
        const string assembly = "/path/to/tests.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, assembly, ["t1", "t2"]);
        using var runner = new ReportingSubsetRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, new HashSet<string> { "t1", "t2" });
        var project = ProjectWith(assembly);
        var discoveredBefore = runner.GetDiscoveredTests(assembly);

        var initialRun = await runner.InitialTestAsync(project.Object);
        initialRun.ExecutedTests.IsEveryTest.ShouldBeTrue();
        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], initialRun);

        runner.GetDiscoveredTests(assembly).ShouldBeSameAs(discoveredBefore);
        _testSet.Count.ShouldBe(2);
        (await RanTestsOfSessionAsync(runner, project.Object, MockMutant(1, TestIdentifierList.EveryTest()).Object))
            .IsEveryTest.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public async Task ExcludeExplicitTestsNotRunInInitialRun_SpansAssemblies_AndKeepsFilteredSessionsExact()
    {
        // The explicit test sits in the second assembly only. A covered mutant's session runs a subset of
        // the tests (the uid filter), so its ran set must stay the exact list of what ran, not EveryTest.
        const string first = "/path/to/first.dll";
        const string second = "/path/to/second.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, first, ["a1", "a2"]);
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, second, ["b1", "explicit"], ["explicit"]);
        using var runner = new ReportingSubsetRunner(
            _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, new HashSet<string> { "a1", "a2", "b1" });
        var project = ProjectWith(first, second);

        var initialRun = await runner.InitialTestAsync(project.Object);
        runner.ExcludeExplicitTestsNotRunInInitialRun([first, second], initialRun);

        runner.GetDiscoveredTests(first)!.Count.ShouldBe(2);
        runner.GetDiscoveredTests(second)!.Select(t => t.Uid).ShouldBe(["b1"]);

        var coveredMutant = MockMutant(1, new TestIdentifierList(new[] { "a1", "b1" }));
        var ranForCovered = await RanTestsOfSessionAsync(runner, project.Object, coveredMutant.Object);
        ranForCovered.IsEveryTest.ShouldBeFalse();
        ranForCovered.GetIdentifiers().ShouldBe(["a1", "b1"], ignoreOrder: true);
        coveredMutant.Object.AssessingTests.IsIncludedIn(ranForCovered).ShouldBeTrue();

        (await RanTestsOfSessionAsync(runner, project.Object, MockMutant(2, TestIdentifierList.EveryTest()).Object))
            .IsEveryTest.ShouldBeTrue();
    }

    [TestMethod]
    public void ExcludeExplicitTestsNotRunInInitialRun_KeepsTheTests_WhenTheInitialRunCrashed()
    {
        const string assembly = "/path/to/tests.dll";
        ReportingSubsetRunner.Discover(_testsByAssembly, _testDescriptions, _testSet, assembly, ["t1", "explicit"], ["explicit"]);
        using var runner = CreateRunner();
        var crashed = TestRunResult.RuntimeError([], new TestIdentifierList(new[] { "t1" }), TestIdentifierList.NoTest(),
            TestIdentifierList.NoTest(), "host crashed", [], TimeSpan.Zero);

        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], crashed);
        runner.ExcludeExplicitTestsNotRunInInitialRun([assembly], new TestRunResult(false, "could not start"));

        runner.GetDiscoveredTests(assembly)!.Count.ShouldBe(2);
        _testSet.Count.ShouldBe(2);
    }

    private static TestRunResult BuildResult(ITestIdentifiers executedTests) =>
        new([], executedTests, TestIdentifierList.NoTest(), TestIdentifierList.NoTest(),
            string.Empty, [], TimeSpan.FromMilliseconds(1));

    /// <summary>
    /// Creates an existing file to stand in for a test assembly, so <see cref="File.Exists"/> passes and
    /// the code under test is reached. It is never loaded or executed.
    /// </summary>
    private string CreateTempAssemblyFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stryker-mtp-test-{Guid.NewGuid():N}.dll");
        File.WriteAllText(path, string.Empty);
        _tempFiles.Add(path);
        return path;
    }

    /// <summary>
    /// Returns a canned per-assembly run result, so aggregation across assemblies can be verified
    /// without starting any test host.
    /// </summary>
    private sealed class StubbedAssemblyRunner : MicrosoftTestingPlatformRunner
    {
        private readonly Dictionary<string, (TestRunResult Result, List<TestNode> Discovered)> _perAssembly;

        public StubbedAssemblyRunner(
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            Dictionary<string, (TestRunResult Result, List<TestNode> Discovered)> perAssembly)
            : base(0, testsByAssembly, testDescriptions, testSet, discoveryLock, NullLogger.Instance)
            => _perAssembly = perAssembly;

        internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
            string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
        {
            var (result, discovered) = _perAssembly[assembly];
            return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((result, false, discovered));
        }
    }

    [TestCleanup]
    public void Cleanup()
    {
        // Clean up any temporary coverage files created during tests (one file per assembly,
        // named stryker-coverage-{processId}-{runnerId}-{assembly}-{hash}.txt)
        for (int id = 1; id <= 20; id++)
        {
            try
            {
                foreach (var coverageFilePath in Directory.GetFiles(Path.GetTempPath(), $"stryker-coverage-{Environment.ProcessId}-{id}-*.txt"))
                {
                    File.Delete(coverageFilePath);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }

        foreach (var tempFile in _tempFiles)
        {
            try
            {
                File.Delete(tempFile);
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [TestMethod, Timeout(1000)]
    public async Task DiscoverTestsAsync_ShouldThrow_WhenAssemblyNotFound()
    {
        // Arrange
        using var runner = new MicrosoftTestingPlatformRunner(
            0,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        var exception = await Should.ThrowAsync<InputException>(() => runner.DiscoverTestsAsync("/nonexistent/assembly.dll"));

        // Assert
        exception.Message.ShouldContain("/nonexistent/assembly.dll");
        exception.Details.ShouldNotBeNullOrEmpty();
    }

    [TestMethod, Timeout(1000)]
    public async Task InitialTestAsync_ShouldReturnTestRunResult()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string> { "/nonexistent/assembly.dll" });

        using var runner = new MicrosoftTestingPlatformRunner(
            0,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        var result = await runner.InitialTestAsync(project.Object);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
        result.FailingTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_ShouldReturnTestRunResult_WithNoAssemblies()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string>());

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);
        var mutants = new List<IMutant> { mutant.Object };

        using var runner = new MicrosoftTestingPlatformRunner(
            0,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
        result.FailingTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_ShouldUseCorrectMutantId_WhenSingleMutant()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string>());

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(42);
        var mutants = new List<IMutant> { mutant.Object };

        using var runner = new MicrosoftTestingPlatformRunner(
            0,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert
        result.ShouldNotBeNull();
        mutant.Verify(x => x.Id, Times.AtLeastOnce);
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_ShouldUseNoMutationId_WhenMultipleMutants()
    {
        // Arrange
        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns(new List<string>());

        var mutant1 = new Mock<IMutant>();
        mutant1.Setup(x => x.Id).Returns(1);
        var mutant2 = new Mock<IMutant>();
        mutant2.Setup(x => x.Id).Returns(2);
        var mutants = new List<IMutant> { mutant1.Object, mutant2.Object };

        using var runner = new MicrosoftTestingPlatformRunner(
            0,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        var result = await runner.TestMultipleMutantsAsync(project.Object, null, mutants, null);

        // Assert
        result.ShouldNotBeNull();
        result.ExecutedTests.ShouldNotBeNull();
    }

    [TestMethod, Timeout(1000)]
    public async Task Dispose_ShouldCleanUpResources()
    {
        // Arrange
        var testableRunner = new TestableRunner(
            123,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Verify mutant file was created
        testableRunner.MutantFilePath.ShouldNotBeNull();
        var mutantFilePath = testableRunner.MutantFilePath;

        // Create the mutant file manually to test deletion
        await File.WriteAllTextAsync(mutantFilePath, "-1");
        File.Exists(mutantFilePath).ShouldBeTrue("Mutant file should exist before disposal");

        // Act
        testableRunner.Dispose();

        // Assert
        testableRunner.DisposedFlagWasSet.ShouldBeTrue("_disposed flag should be set to true");
        testableRunner.DisposeLogicExecutedCount.ShouldBe(1, "Dispose logic should execute once on first call");
        File.Exists(mutantFilePath).ShouldBeFalse("Mutant file should be deleted after disposal");

        // Act - Second disposal (verify idempotency via _disposed flag check)
        testableRunner.Dispose();

        // Assert
        testableRunner.DisposeLogicExecutedCount.ShouldBe(1, "Dispose logic should only execute once due to _disposed flag check preventing re-execution");
    }

    [TestMethod, Timeout(1000)]
    public void SetCoverageMode_ShouldEnableCoverageMode()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            1,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Act
        runner.SetCoverageMode(true);

        // Assert
        runner.IsCoverageModeEnabled.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void SetCoverageMode_ShouldDisableCoverageMode()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            2,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        runner.SetCoverageMode(true);

        // Act
        runner.SetCoverageMode(false);

        // Assert
        runner.IsCoverageModeEnabled.ShouldBeFalse();
    }

    [TestMethod, Timeout(1000)]
    public void SetCoverageMode_ShouldBeIdempotent_WhenCalledWithTrue()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            3,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        runner.SetCoverageMode(true);

        // Act - Call with same value
        runner.SetCoverageMode(true);

        // Assert - Should still be enabled and not throw any exceptions
        runner.IsCoverageModeEnabled.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public void SetCoverageMode_ShouldBeIdempotent_WhenCalledWithFalse()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            4,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Default is false, so calling it again should be idempotent
        runner.IsCoverageModeEnabled.ShouldBeFalse();

        // Act - Call with same value as default
        runner.SetCoverageMode(false);

        // Assert - Should still be disabled and not throw any exceptions
        runner.IsCoverageModeEnabled.ShouldBeFalse();
    }

    [TestMethod, Timeout(1000)]
    public void SetCoverageMode_ShouldDeleteCoverageFile_WhenEnabling()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            5,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Create a coverage file
        File.WriteAllText(runner.CoverageFilePath, "1,2,3;4,5,6");
        File.Exists(runner.CoverageFilePath).ShouldBeTrue();

        // Act
        runner.SetCoverageMode(true);

        // Assert
        File.Exists(runner.CoverageFilePath).ShouldBeFalse("Coverage file should be deleted when enabling coverage mode");
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldReturnEmptyLists_WhenFileDoesNotExist()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            6,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Ensure file doesn't exist
        if (File.Exists(runner.CoverageFilePath))
        {
            File.Delete(runner.CoverageFilePath);
        }

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBeEmpty();
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldReturnEmptyLists_WhenFileIsEmpty()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            7,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBeEmpty();
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldReturnEmptyLists_WhenFileContainsOnlyWhitespace()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            8,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "   \n\t  ");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBeEmpty();
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldParseCoveredMutantsOnly()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            9,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "1,2,3");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 2, 3 });
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldParseBothCoveredAndStaticMutants()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            10,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "1,2,3;4,5,6");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 2, 3 });
        staticMutants.ShouldBe(new[] { 4, 5, 6 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleEmptyCoveredSection()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            11,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, ";4,5,6");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBeEmpty();
        staticMutants.ShouldBe(new[] { 4, 5, 6 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleEmptyStaticSection()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            12,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "1,2,3;");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 2, 3 });
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleDataWithSpaces()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            13,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, " 1 , 2 , 3 ; 4 , 5 , 6 ");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 2, 3 });
        staticMutants.ShouldBe(new[] { 4, 5, 6 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldSkipInvalidNumbers()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            14,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "1,invalid,3;4,bad,6");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 3 });
        staticMutants.ShouldBe(new[] { 4, 6 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleMixedValidAndInvalidData()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            15,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "1,,3,notanumber,5;,,7,xyz,9");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 1, 3, 5 });
        staticMutants.ShouldBe(new[] { 7, 9 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldReturnEmptyLists_OnFileReadException()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            16,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        // Create a locked file by opening it exclusively
        using var fileStream = new FileStream(runner.CoverageFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
        var writer = new StreamWriter(fileStream);
        writer.Write("1,2,3;4,5,6");
        writer.Flush();

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBeEmpty();
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleSingleMutantId()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            17,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "42;");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 42 });
        staticMutants.ShouldBeEmpty();
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleLargeNumbers()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            18,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "2147483647;2147483646");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { 2147483647 });
        staticMutants.ShouldBe(new[] { 2147483646 });
    }

    [TestMethod, Timeout(1000)]
    public void ReadCoverageData_ShouldHandleNegativeNumbers()
    {
        // Arrange
        using var runner = new TestableRunnerForCoverage(
            19,
            _testsByAssembly,
            _testDescriptions,
            _testSet,
            _discoveryLock,
            NullLogger.Instance);

        File.WriteAllText(runner.CoverageFilePath, "-1,2,-3;4,-5");

        // Act
        var (coveredMutants, staticMutants) = runner.ReadCoverageData();

        // Assert
        coveredMutants.ShouldBe(new[] { -1, 2, -3 });
        staticMutants.ShouldBe(new[] { 4, -5 });
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_SetsSessionTimedOut_WhenAssemblyTimesOut()
    {
        var assembly = "/fake/assembly.dll";
        var testNode = new TestNode("test-uid-1", "TestMethod1", "test", "discovered");
        _testsByAssembly[assembly] = [testNode];
        _testDescriptions["test-uid-1"] = new MtpTestDescription(testNode);

        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns([assembly]);

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(500);

        using var runner = new TimeoutSimulatingRunner(
            0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, NullLogger.Instance);

        var result = await runner.TestMultipleMutantsAsync(project.Object, timeoutCalc.Object, [mutant.Object], null);

        result.SessionTimedOut.ShouldBeTrue();
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_DoesNotSetSessionTimedOut_WhenNoTimeout()
    {
        var assembly = "/fake/assembly.dll";
        var testNode = new TestNode("test-uid-1", "TestMethod1", "test", "discovered");
        _testsByAssembly[assembly] = [testNode];
        _testDescriptions["test-uid-1"] = new MtpTestDescription(testNode);

        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns([assembly]);

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(500);

        using var runner = new NoTimeoutSimulatingRunner(
            0, _testsByAssembly, _testDescriptions, _testSet, _discoveryLock, NullLogger.Instance);

        var result = await runner.TestMultipleMutantsAsync(project.Object, timeoutCalc.Object, [mutant.Object], null);

        result.SessionTimedOut.ShouldBeFalse();
    }

    [TestMethod, Timeout(1000)]
    public async Task TestMultipleMutantsAsync_TimeOutMutant_WhenSingleTest_TimesOut()
    {
        var assembly = "/fake/assembly.dll";
        var testNode = new TestNode("test-uid-1", "TestMethod1", "test", "discovered");
        _testsByAssembly[assembly] = [testNode];
        _testDescriptions["test-uid-1"] = new MtpTestDescription(testNode);

        var project = new Mock<IProjectAndTests>();
        project.Setup(x => x.GetTestAssemblies()).Returns([assembly]);

        var mutant = new Mock<IMutant>();
        mutant.Setup(x => x.Id).Returns(1);

        var timeoutCalc = new Mock<ITimeoutValueCalculator>();
        timeoutCalc.Setup(x => x.CalculateTimeoutValue(It.IsAny<int>())).Returns(500);

        using var runner = new TestTimeoutSimulatingRunner(
            0, _testsByAssembly, _testDescriptions, _testSet, new TestIdentifierList("1") ,_discoveryLock, NullLogger.Instance);

        var result = await runner.TestMultipleMutantsAsync(project.Object, timeoutCalc.Object, [mutant.Object], null);

        result.SessionTimedOut.ShouldBeFalse();
        result.TimedOutTests.Count.ShouldBe(1);
    }

    private class TestableRunner : MicrosoftTestingPlatformRunner
    {
        private int _disposeLogicExecutedCount;

        public TestableRunner(
            int id,
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            ILogger logger)
            : base(id, testsByAssembly, testDescriptions, testSet, discoveryLock, logger)
        {
        }

        public bool DisposedFlagWasSet { get; private set; }
        public int DisposeLogicExecutedCount => _disposeLogicExecutedCount;

        public override void Dispose(bool disposing)
        {
            var wasDisposedBefore = _disposed;

            base.Dispose(disposing);

            var wasDisposedAfter = _disposed;

            if (!wasDisposedBefore && wasDisposedAfter)
            {
                _disposeLogicExecutedCount++;
                DisposedFlagWasSet = true;
            }
        }
    }

    private class TestableRunnerForCoverage : MicrosoftTestingPlatformRunner
    {
        public TestableRunnerForCoverage(
            int id,
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            ILogger logger)
            : base(id, testsByAssembly, testDescriptions, testSet, discoveryLock, logger)
        {
        }

        public string CoverageFilePath => GetCoverageFilePath("TestableCoverage.dll");

        public bool IsCoverageModeEnabled => _coverageMode;
    }

    private class TimeoutSimulatingRunner : MicrosoftTestingPlatformRunner
    {
        public TimeoutSimulatingRunner(
            int id,
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            ILogger logger)
            : base(id, testsByAssembly, testDescriptions, testSet, discoveryLock, logger) { }

        internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
            string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
        {
            var discoveredTests = GetDiscoveredTests(assembly);
            var result = new TestRunResult(
                Array.Empty<IFrameworkTestDescription>(),
                TestIdentifierList.EveryTest(),
                TestIdentifierList.NoTest(),
                TestIdentifierList.NoTest(),
                string.Empty,
                Enumerable.Empty<string>(),
                TimeSpan.Zero);
            return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((result, true, discoveredTests));
        }
    }

    private class TestTimeoutSimulatingRunner : MicrosoftTestingPlatformRunner
    {
        private readonly TestIdentifierList _timeOutSet;

        public TestTimeoutSimulatingRunner(
            int id,
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            TestIdentifierList timeOutSet,
            object discoveryLock,
            ILogger logger)
            : base(id, testsByAssembly, testDescriptions, testSet, discoveryLock, logger) =>
            _timeOutSet = timeOutSet;

        internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
            string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
        {
            var discoveredTests = GetDiscoveredTests(assembly);
            var result = new TestRunResult(
                Array.Empty<IFrameworkTestDescription>(),
                TestIdentifierList.EveryTest(),
                TestIdentifierList.NoTest(),
                _timeOutSet,
                string.Empty,
                Enumerable.Empty<string>(),
                TimeSpan.Zero);
            return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((result, false, discoveredTests));
        }
    }

    private class NoTimeoutSimulatingRunner : MicrosoftTestingPlatformRunner
    {
        public NoTimeoutSimulatingRunner(
            int id,
            Dictionary<string, List<TestNode>> testsByAssembly,
            Dictionary<string, MtpTestDescription> testDescriptions,
            TestSet testSet,
            object discoveryLock,
            ILogger logger)
            : base(id, testsByAssembly, testDescriptions, testSet, discoveryLock, logger) { }

        internal override Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
            string assembly, ITimeoutValueCalculator? timeoutCalc, IReadOnlyList<IMutant>? mutants = null, Func<TestNode, bool>? testUidFilter = null)
        {
            var discoveredTests = GetDiscoveredTests(assembly);
            var result = new TestRunResult(
                Array.Empty<IFrameworkTestDescription>(),
                TestIdentifierList.EveryTest(),
                TestIdentifierList.NoTest(),
                TestIdentifierList.NoTest(),
                string.Empty,
                Enumerable.Empty<string>(),
                TimeSpan.Zero);
            return Task.FromResult<(TestRunResult?, bool, List<TestNode>?)>((result, false, discoveredTests));
        }
    }
}
