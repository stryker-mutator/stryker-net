using Microsoft.Extensions.Logging;
using Microsoft.Testing.Platform.ServerMode.Client;
using Moq;
using Shouldly;
using Stryker.TestRunner.MicrosoftTestPlatform.Models;

namespace Stryker.TestRunner.MicrosoftTestPlatform.UnitTest;

[TestClass]
public class TestingPlatformClientTests
{
    private readonly Mock<IMtpServerClient> _mtpClient = new();
    private readonly Mock<IProcessHandle> _processHandle = new();
    private readonly Mock<ILogger> _logger = new();

    private TestingPlatformClient CreateClient()
        => new(_mtpClient.Object, _processHandle.Object, _logger.Object);

    [TestMethod]
    public async Task InitializeAsync_ForwardsToSourceClient()
    {
        _mtpClient.Setup(client => client.InitializeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateCapabilities());

        using var client = CreateClient();
        await client.InitializeAsync();

        _mtpClient.Verify(sourceClient => sourceClient.InitializeAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task DiscoverTestsAsync_MapsSourceClientUpdates()
    {
        var sourceUpdate = CreateUpdate(
            uid: "test-1",
            displayName: "My test",
            executionState: TestNodeStates.Discovered,
            filePath: "Tests.cs",
            lineStart: 42,
            lineEnd: 44,
            typeName: "Tests",
            methodName: "MyTest");

        _mtpClient.Setup(client => client.DiscoverTestsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => RaiseUpdates(sourceUpdate))
            .Returns(Task.CompletedTask);

        TestNodeUpdate[]? updates = null;
        using var client = CreateClient();
        await client.DiscoverTestsAsync(received =>
        {
            updates = received;
            return Task.CompletedTask;
        });

        updates.ShouldNotBeNull();
        updates.Length.ShouldBe(1);
        updates[0].ParentUid.ShouldBe("parent");
        updates[0].Node.ShouldBe(new TestNode(
            "test-1",
            "My test",
            "action",
            TestNodeStates.Discovered,
            "Tests.cs",
            42,
            44,
            "Tests",
            "MyTest"));
    }

    [TestMethod]
    [DataRow(31_000d, 31_000d)]
    [DataRow(12L, 12d)]
    [DataRow(null, null)]
    public async Task RunTestsAsync_MapsTheReportedDuration(object? reported, double? expected)
    {
        var sourceUpdate = CreateUpdate(durationMilliseconds: reported);
        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => RaiseUpdates(sourceUpdate))
            .ReturnsAsync(new MtpRunResult([]));

        TestNodeUpdate[]? updates = null;
        using var client = CreateClient();
        await client.RunTestsAsync(received =>
        {
            updates = received;
            return Task.CompletedTask;
        });

        updates.ShouldNotBeNull();
        updates.Single().Node.DurationMilliseconds.ShouldBe(expected);
    }

    public static IEnumerable<object?[]> TraitCases =>
    [
        [null, false],
        [new object?[] { new Dictionary<string, object?> { ["Explicit"] = "" } }, true],
        [new object?[] { new Dictionary<string, object?> { ["Category"] = "Slow" }, new Dictionary<string, object?> { ["Explicit"] = "Needs a real cloud" } }, true],
        [new object?[] { new Dictionary<string, object?> { ["Category"] = "Explicit" } }, false],
    ];

    [TestMethod]
    [DynamicData(nameof(TraitCases))]
    public async Task DiscoverTestsAsync_FlagsTestsWithAnExplicitTrait(object?[]? traits, bool expected)
    {
        var sourceUpdate = CreateUpdate(executionState: TestNodeStates.Discovered, traits: traits);
        _mtpClient.Setup(client => client.DiscoverTestsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => RaiseUpdates(sourceUpdate))
            .Returns(Task.CompletedTask);

        TestNodeUpdate[]? updates = null;
        using var client = CreateClient();
        await client.DiscoverTestsAsync(received =>
        {
            updates = received;
            return Task.CompletedTask;
        });

        updates.ShouldNotBeNull();
        updates.Single().Node.IsExplicit.ShouldBe(expected);
    }

    [TestMethod]
    public async Task DiscoverTestsAsync_AwaitsUpdateCallback()
    {
        var callbackCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mtpClient.Setup(client => client.DiscoverTestsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => RaiseUpdates(CreateUpdate()))
            .Returns(Task.CompletedTask);

        using var client = CreateClient();
        var discovery = client.DiscoverTestsAsync(_ => callbackCompletion.Task);

        discovery.IsCompleted.ShouldBeFalse();
        callbackCompletion.SetResult();
        await discovery;
    }

    [TestMethod]
    public async Task RunTestsAsync_MapsFailureDetails()
    {
        var sourceUpdate = CreateUpdate(
            executionState: TestNodeStates.Failed,
            errorMessage: "Expected 1 but was 2",
            errorStackTrace: "   at Tests.MyTest() in Tests.cs:line 42");

        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => RaiseUpdates(sourceUpdate))
            .ReturnsAsync(new MtpRunResult([]));

        TestNodeUpdate[]? updates = null;
        using var client = CreateClient();
        await client.RunTestsAsync(received =>
        {
            updates = received;
            return Task.CompletedTask;
        });

        updates.ShouldNotBeNull();
        updates.Length.ShouldBe(1);
        updates[0].Node.ErrorMessage.ShouldBe("Expected 1 but was 2");
        updates[0].Node.ErrorStackTrace.ShouldBe("   at Tests.MyTest() in Tests.cs:line 42");
    }

    [TestMethod]
    public async Task RunTestsAsync_WithoutSelection_RunsAllTests()
    {
        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MtpRunResult([]));

        using var client = CreateClient();
        await client.RunTestsAsync(_ => Task.CompletedTask);

        _mtpClient.Verify(sourceClient => sourceClient.RunTestsAsync(It.IsAny<CancellationToken>()), Times.Once);
        _mtpClient.Verify(
            sourceClient => sourceClient.RunTestsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestMethod]
    public async Task RunTestsAsync_WithSelection_SendsOnlyTestUids()
    {
        var tests = new[]
        {
            new TestNode("test-1", "Test 1", "action", TestNodeStates.Discovered),
            new TestNode("test-2", "Test 2", "action", TestNodeStates.Discovered)
        };
        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MtpRunResult([]));

        using var client = CreateClient();
        await client.RunTestsAsync(_ => Task.CompletedTask, tests);

        _mtpClient.Verify(
            sourceClient => sourceClient.RunTestsAsync(
                It.Is<IReadOnlyCollection<string>>(uids => uids.SequenceEqual(new[] { "test-1", "test-2" })),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestMethod]
    public async Task RunTestsAsync_ForwardsCancellation()
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MtpRunResult([]));

        using var client = CreateClient();
        await client.RunTestsAsync(_ => Task.CompletedTask, cancellationToken: cancellationTokenSource.Token);

        _mtpClient.Verify(
            sourceClient => sourceClient.RunTestsAsync(cancellationTokenSource.Token),
            Times.Once);
    }

    [TestMethod]
    public async Task RunTestsAsync_SerializesRequests()
    {
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocationCount = 0;

        _mtpClient.Setup(client => client.RunTestsAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref invocationCount) == 1)
                {
                    firstRequestStarted.SetResult();
                    await releaseFirstRequest.Task;
                }

                return new MtpRunResult([]);
            });

        using var client = CreateClient();
        var firstRequest = client.RunTestsAsync(_ => Task.CompletedTask);
        await firstRequestStarted.Task;
        var secondRequest = client.RunTestsAsync(_ => Task.CompletedTask);

        _mtpClient.Verify(sourceClient => sourceClient.RunTestsAsync(It.IsAny<CancellationToken>()), Times.Once);

        releaseFirstRequest.SetResult();
        await Task.WhenAll(firstRequest, secondRequest);

        _mtpClient.Verify(sourceClient => sourceClient.RunTestsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    public async Task ExitAsync_Gracefully_SendsExit()
    {
        _mtpClient.Setup(client => client.ExitAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var client = CreateClient();
        await client.ExitAsync();

        _mtpClient.Verify(sourceClient => sourceClient.ExitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task ExitAsync_Forcefully_DisposesConnection()
    {
        var client = CreateClient();

        await client.ExitAsync(gracefully: false);

        _mtpClient.Verify(sourceClient => sourceClient.Dispose(), Times.Once);
    }

    [TestMethod]
    public async Task WaitServerProcessExitAsync_ReturnsProcessExitCode()
    {
        _processHandle.Setup(process => process.WaitForExitAsync()).ReturnsAsync(42);
        _processHandle.SetupGet(process => process.ExitCode).Returns(42);

        using var client = CreateClient();
        var exitCode = await client.WaitServerProcessExitAsync();

        exitCode.ShouldBe(42);
    }

    [TestMethod]
    public void LogReceived_LogsServerMessageAtDebugWithOriginalLevel()
    {
        using var client = CreateClient();

        _mtpClient.Raise(
            sourceClient => sourceClient.LogReceived += null,
            new MtpLogEventArgs("Warning", "Unhandled task exception"));

        _logger.Verify(
            logger => logger.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state!.ToString() == "MTP server Warning: Unhandled task exception"),
                It.IsAny<Exception>(),
                (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()),
            Times.Once);
        _logger.VerifyNoOtherCalls();
    }

    [TestMethod]
    public void Dispose_DisposesSourceClientButNotProcessHandle()
    {
        var client = CreateClient();

        client.Dispose();

        _mtpClient.Verify(sourceClient => sourceClient.Dispose(), Times.Once);
    }

    private void RaiseUpdates(params MtpTestNodeUpdate[] updates)
        => _mtpClient.Raise(
            client => client.TestNodesUpdated += null,
            new MtpTestNodeUpdateEventArgs(Guid.NewGuid(), updates));

    private static MtpServerCapabilities CreateCapabilities()
        => new(
            serverProcessId: 1,
            serverName: "test-server",
            serverVersion: "1.0.0",
            supportsDiscovery: true,
            multiRequestSupport: false,
            vstestProviderSupport: false,
            supportsAttachments: false,
            multiConnectionProvider: false);

    private static MtpTestNodeUpdate CreateUpdate(
        string uid = "test-1",
        string displayName = "Test 1",
        string executionState = TestNodeStates.Passed,
        string? filePath = null,
        int? lineStart = null,
        int? lineEnd = null,
        string? typeName = null,
        string? methodName = null,
        object? durationMilliseconds = null,
        string? errorMessage = null,
        string? errorStackTrace = null,
        object?[]? traits = null)
    {
        var node = new Dictionary<string, object?>
        {
            ["uid"] = uid,
            ["display-name"] = displayName,
            ["node-type"] = "action",
            ["execution-state"] = executionState
        };

        AddIfNotNull(node, "location.file", filePath);
        AddIfNotNull(node, "location.line-start", lineStart);
        AddIfNotNull(node, "location.line-end", lineEnd);
        AddIfNotNull(node, "location.type", typeName);
        AddIfNotNull(node, "location.method", methodName);
        AddIfNotNull(node, "time.duration-ms", durationMilliseconds);
        AddIfNotNull(node, "error.message", errorMessage);
        AddIfNotNull(node, "error.stacktrace", errorStackTrace);
        AddIfNotNull(node, "traits", traits);

        return new MtpTestNodeUpdate(node, "parent");
    }

    private static void AddIfNotNull(IDictionary<string, object?> values, string key, object? value)
    {
        if (value is not null)
        {
            values[key] = value;
        }
    }
}
