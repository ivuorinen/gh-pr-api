using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.Services;
using Microsoft.Extensions.Options;

namespace GhPrApi.Tests;

internal sealed class FixedTimeProvider : TimeProvider
{
    private readonly DateTimeOffset _now;

    public FixedTimeProvider(DateTimeOffset now)
    {
        _now = now;
    }

    public override DateTimeOffset GetUtcNow() => _now;
}

internal sealed class FakeOptionsMonitor<T> : IOptionsMonitor<T>
{
    public FakeOptionsMonitor(T currentValue)
    {
        CurrentValue = currentValue;
    }

    public T CurrentValue { get; set; }

    public T Get(string? name) => CurrentValue;

    public IDisposable OnChange(Action<T, string?> listener) => NullDisposable.Instance;
}

// Outside FakeOptionsMonitor<T>, so every closed generic type shares the one instance.
internal sealed class NullDisposable : IDisposable
{
    public static NullDisposable Instance { get; } = new();

    public void Dispose()
    {
        // FakeOptionsMonitor never calls a change listener, so there is no registration to undo.
    }
}

internal static class TestSupport
{
    public static PullRequestReportBuilder CreateBuilder(DateTimeOffset now) => new(
        new ReviewNormalizer(),
        new CiNormalizer(),
        new BranchNormalizer(),
        new RobotDetector(),
        new DependencyNameDetector(),
        new SecurityDetector(),
        new FixedTimeProvider(now));

    /// <summary>A complete, untruncated report: the case most tests build.</summary>
    public static PullRequestReport Build(
        this PullRequestReportBuilder builder,
        string owner,
        IReadOnlyList<GitHubPullRequest> pullRequests) =>
        builder.Build(owner, pullRequests, truncated: false, unresolved: null);
}
