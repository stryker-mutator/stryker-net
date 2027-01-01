using Stryker.TestRunner.MicrosoftTestPlatform.Models;

namespace Stryker.TestRunner.MicrosoftTestPlatform;

/// <summary>
/// Abstracts the TestingPlatformClient for testability of AssemblyTestServer.
/// </summary>
public interface ITestingPlatformClient : IDisposable
{
    /// <summary>
    /// What the server said when it was initialized. False means that it runs the tests in a child process
    /// and never answers a discovery or run request itself.
    /// </summary>
    bool SupportsDiscovery { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task ExitAsync(bool gracefully = true);
    Task<int> WaitServerProcessExitAsync();
    Task DiscoverTestsAsync(Func<TestNodeUpdate[], Task> action, CancellationToken cancellationToken = default);
    Task RunTestsAsync(Func<TestNodeUpdate[], Task> action, TestNode[]? testNodes = null, CancellationToken cancellationToken = default);
}
