using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class PullRequestReportBuilderTests
{
    [Fact]
    public void Build_marks_an_unresolved_pull_request_as_unknown_ci()
    {
        var builder = TestSupport.CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));
        var pullRequest = TestPullRequests.Create(number: 1) with { StatusUnresolved = true };

        var report = builder.Build("ivuorinen", [pullRequest], false, ["ivuorinen/example#1"]);

        var item = report.Groups.SelectMany(static g => g.PullRequests ?? []).Single();
        Assert.Equal(NormalizedValues.Ci.Unknown, item.Ci);
        Assert.True(report.Degraded);
        Assert.Equal(["ivuorinen/example#1"], report.Unresolved);
    }

    [Fact]
    public void Build_is_not_degraded_when_nothing_is_unresolved()
    {
        var builder = TestSupport.CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));

        var report = builder.Build("ivuorinen", [TestPullRequests.Create(number: 1)]);

        Assert.False(report.Degraded);
        Assert.Null(report.Unresolved);
    }

    [Fact]
    public void Unknown_ci_does_not_get_promoted_above_failing_or_stale()
    {
        var builder = TestSupport.CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));
        var unresolved = TestPullRequests.Create(number: 1) with { StatusUnresolved = true };
        var failing = TestPullRequests.Create(number: 2) with
        {
            StatusDetails = new GitHubPullRequestStatusDetails(
                [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "FAILURE", null, true)],
                [],
                RequiresStatusChecks: true),
        };

        var report = builder.Build("ivuorinen", [unresolved, failing]);

        var items = report.Groups.SelectMany(static g => g.PullRequests ?? []).ToArray();
        Assert.Equal(2, items[0].Number);
        Assert.Equal(NormalizedValues.Ci.Failing, items[0].Ci);
        Assert.Equal(NormalizedValues.Ci.Unknown, items[1].Ci);
    }

    [Fact]
    public void Build_returns_no_open_prs_message_when_empty()
    {
        var builder = CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));

        var report = builder.Build("ivuorinen", []);

        Assert.Equal(0, report.TotalCount);
        Assert.Empty(report.Groups);
        Assert.Equal("No open PRs.", report.Message);
    }

    [Fact]
    public void Build_groups_security_before_human_and_robots()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var pullRequests = new[]
        {
            TestPullRequests.Create(number: 1) with
            {
                Title = "Add feature",
                CreatedAt = now.AddDays(-1),
                Author = new("ivuorinen", "User"),
            },
            TestPullRequests.Create(number: 2) with
            {
                Title = "chore(deps): update eslint to v10",
                CreatedAt = now.AddDays(-2),
                Author = new("renovate[bot]", "Bot"),
                HeadRefName = "renovate/eslint-10.0.0",
            },
            TestPullRequests.Create(number: 3) with
            {
                Title = "fix CVE-2026-12345",
                CreatedAt = now.AddDays(-4),
                Author = new("dependabot[bot]", "Bot"),
                HeadRefName = "dependabot/npm_and_yarn/example-1.2.3",
            },
        };

        var report = builder.Build("ivuorinen", pullRequests);

        Assert.Equal(3, report.TotalCount);
        Assert.Collection(
            report.Groups,
            easyWins => Assert.Equal(NormalizedValues.Group.EasyWinsKey, easyWins.Key),
            security => Assert.Equal(NormalizedValues.Group.SecurityUpdatesKey, security.Key),
            human => Assert.Equal(NormalizedValues.Group.HumanPullRequestsKey, human.Key),
            robots => Assert.Equal(NormalizedValues.Group.RobotsKey, robots.Key));
    }

    [Fact]
    public void Build_combines_prefixes_in_required_order()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var statusDetails = new GitHubPullRequestStatusDetails(
            [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "FAILURE", State: null, IsRequired: true)],
            ["build"],
            RequiresStatusChecks: true);
        var pullRequest = TestPullRequests.Create() with
        {
            Title = "fix CVE-2026-12345",
            CreatedAt = now.AddDays(-4),
            IsDraft = true,
            StatusDetails = statusDetails,
        };

        var report = builder.Build("ivuorinen", [pullRequest]);
        var item = Assert.Single(report.Groups[0].PullRequests!);

        Assert.Equal(
            new[] { NormalizedValues.Prefix.Security, NormalizedValues.Prefix.Failing, NormalizedValues.Prefix.Stale, NormalizedValues.Prefix.Draft },
            item.Prefixes);
    }

    [Fact]
    public void Build_groups_same_dependency_across_repositories()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var first = TestPullRequests.Create("ivuorinen/one", number: 1) with
        {
            Author = new("renovate[bot]", "Bot"),
            HeadRefName = "renovate/eslint-10.0.0",
        };
        var second = TestPullRequests.Create("ivuorinen/two", number: 2) with
        {
            Author = new("renovate[bot]", "Bot"),
            HeadRefName = "renovate/eslint-10.0.0",
        };

        var report = builder.Build("ivuorinen", [first, second]);
        var robots = Assert.Single(report.Groups, static group => group.Key == NormalizedValues.Group.RobotsKey);
        var dependencyGroup = Assert.Single(robots.DependencyGroups!);

        Assert.Equal("eslint", dependencyGroup.DependencyName);
        Assert.Equal(2, dependencyGroup.PullRequests.Count);
    }

    [Fact]
    public void Easy_wins_is_the_first_group_and_lists_oldest_first()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var pullRequests = new[]
        {
            TestPullRequests.Create(number: 1) with { CreatedAt = now.AddDays(-1) },
            TestPullRequests.Create(number: 5) with { CreatedAt = now.AddDays(-5) },
            TestPullRequests.Create(number: 3) with { CreatedAt = now.AddDays(-3) },
        };

        var report = builder.Build("ivuorinen", pullRequests);

        Assert.Equal(NormalizedValues.Group.EasyWinsKey, report.Groups[0].Key);
        Assert.Equal(NormalizedValues.Group.EasyWinsTitle, report.Groups[0].Title);
        Assert.Equal([5, 3, 1], report.Groups[0].PullRequests!.Select(static item => item.Number));
    }

    [Fact]
    public void Easy_wins_excludes_pull_requests_that_are_not_ready()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var failingChecks = new GitHubPullRequestStatusDetails(
            [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "FAILURE", State: null, IsRequired: true)],
            ["build"],
            RequiresStatusChecks: true);
        var pendingChecks = new GitHubPullRequestStatusDetails(
            [new GitHubStatusCheck("CheckRun", "build", "IN_PROGRESS", Conclusion: null, State: null, IsRequired: true)],
            ["build"],
            RequiresStatusChecks: true);
        var pullRequests = new[]
        {
            TestPullRequests.Create(number: 1) with { StatusDetails = failingChecks },
            TestPullRequests.Create(number: 2) with { StatusUnresolved = true },
            TestPullRequests.Create(number: 3) with { StatusDetails = pendingChecks },
            TestPullRequests.Create(number: 4) with { IsDraft = true },
            TestPullRequests.Create(number: 5) with { MergeStateStatus = "DIRTY", Mergeable = "CONFLICTING" },
            TestPullRequests.Create(number: 6) with { ReviewDecision = "CHANGES_REQUESTED" },
        };

        var report = builder.Build("ivuorinen", pullRequests);

        Assert.Equal(6, report.TotalCount);
        Assert.DoesNotContain(report.Groups, static group => group.Key == NormalizedValues.Group.EasyWinsKey);
    }

    [Fact]
    public void Easy_wins_excludes_a_red_pull_request_in_an_unprotected_repository()
    {
        // Branch protection is off by default on new repositories, so nothing reports as
        // "required". A failed build there must not read as passing and be recommended as ready
        // to merge -- that is the whole promise of this section.
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var unprotectedAndRed = new GitHubPullRequestStatusDetails(
            [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "FAILURE", State: null, IsRequired: false)],
            [],
            RequiresStatusChecks: false);

        var report = builder.Build("ivuorinen", [TestPullRequests.Create(number: 1) with { StatusDetails = unprotectedAndRed }]);

        Assert.Equal(NormalizedValues.Ci.Failing, report.Groups.SelectMany(static g => g.PullRequests ?? []).Single().Ci);
        Assert.DoesNotContain(report.Groups, static group => group.Key == NormalizedValues.Group.EasyWinsKey);
    }

    [Fact]
    public void Easy_wins_does_not_remove_the_pull_request_from_its_normal_group()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var pullRequest = TestPullRequests.Create(number: 7) with
        {
            Author = new("renovate[bot]", "Bot"),
            HeadRefName = "renovate/eslint-10.0.0",
        };

        var report = builder.Build("ivuorinen", [pullRequest]);

        var easyWins = Assert.Single(report.Groups, static group => group.Key == NormalizedValues.Group.EasyWinsKey);
        var robots = Assert.Single(report.Groups, static group => group.Key == NormalizedValues.Group.RobotsKey);

        Assert.Equal(7, Assert.Single(easyWins.PullRequests!).Number);
        Assert.Equal(7, Assert.Single(Assert.Single(robots.DependencyGroups!).PullRequests).Number);
        Assert.Equal(1, report.TotalCount);
    }

    [Fact]
    public void Build_passes_truncated_flag_through_to_the_report()
    {
        var builder = CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero));

        var truncatedEmpty = builder.Build("ivuorinen", [], truncated: true, unresolved: null);
        var truncatedNonEmpty = builder.Build("ivuorinen", [TestPullRequests.Create()], truncated: true, unresolved: null);

        Assert.True(truncatedEmpty.Truncated);
        Assert.True(truncatedNonEmpty.Truncated);
    }

    private static PullRequestReportBuilder CreateBuilder(DateTimeOffset now) => TestSupport.CreateBuilder(now);
}
