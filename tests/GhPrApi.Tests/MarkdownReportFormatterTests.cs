using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class MarkdownReportFormatterTests
{
    [Fact]
    public void Format_returns_exact_no_open_prs_message_when_empty()
    {
        var formatter = new MarkdownReportFormatter();
        var report = new PullRequestReport(
            "ivuorinen",
            new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero),
            TotalCount: 0,
            Groups: [],
            Message: "No open PRs.");

        var markdown = formatter.Format(report);

        Assert.Equal("No open PRs.", markdown);
    }

    [Fact]
    public void Format_outputs_compact_markdown_with_groups_dependency_groups_and_prefixes()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var statusDetails = new GitHubPullRequestStatusDetails(
            [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "FAILURE", State: null, IsRequired: true)],
            ["build"],
            RequiresStatusChecks: true);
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
                CreatedAt = now.AddDays(-5),
                Author = new("renovate[bot]", "Bot"),
                HeadRefName = "renovate/eslint-10.0.0",
                StatusDetails = statusDetails,
            },
        };
        var report = builder.Build("ivuorinen", pullRequests);
        var formatter = new MarkdownReportFormatter();

        var markdown = formatter.Format(report);

        Assert.Contains("## Human PRs", markdown);
        Assert.Contains("- ivuorinen/example#1: Add feature — ivuorinen — open 1d — review: awaiting review — ci: passing — branch: up to date — https://github.com/ivuorinen/example/pull/1", markdown);
        Assert.Contains("## Robots", markdown);
        Assert.Contains("### eslint", markdown);
        Assert.Contains("- [FAILING STALE] ivuorinen/example#2: chore(deps): update eslint to v10 — renovate[bot] — open 5d — review: awaiting review — ci: failing — branch: up to date — https://github.com/ivuorinen/example/pull/2", markdown);
    }

    [Fact]
    public void Format_puts_easy_wins_first()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var pullRequests = new[]
        {
            TestPullRequests.Create(number: 1) with { Title = "Add feature", CreatedAt = now.AddDays(-1) },
            TestPullRequests.Create(number: 2) with
            {
                Title = "fix CVE-2026-12345",
                CreatedAt = now.AddDays(-2),
                Author = new("dependabot[bot]", "Bot"),
                HeadRefName = "dependabot/npm_and_yarn/example-1.2.3",
            },
        };
        var report = builder.Build("ivuorinen", pullRequests);
        var formatter = new MarkdownReportFormatter();

        var markdown = formatter.Format(report);

        Assert.StartsWith("## Easy wins", markdown);
        Assert.True(markdown.IndexOf("## Easy wins", StringComparison.Ordinal) < markdown.IndexOf("## Security updates", StringComparison.Ordinal));
        Assert.True(markdown.IndexOf("## Security updates", StringComparison.Ordinal) < markdown.IndexOf("## Human PRs", StringComparison.Ordinal));
    }

    [Fact]
    public void Format_escapes_untrusted_github_content()
    {
        // PR titles on public repositories are attacker-controlled -- any outside contributor
        // picks one -- and most Markdown renderers pass raw HTML through. The HTML formatter has
        // had this guarantee since the start; this is the same one for the text format.
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var builder = CreateBuilder(now);
        var pullRequest = TestPullRequests.Create() with
        {
            Title = "<img src=x onerror=alert(1)> [bot]: https://evil.example",
            CreatedAt = now,
        };
        var report = builder.Build("ivuorinen", [pullRequest]);
        var formatter = new MarkdownReportFormatter();

        var markdown = formatter.Format(report);

        Assert.DoesNotContain("<img src=x onerror=alert(1)>", markdown, StringComparison.Ordinal);
        Assert.Contains(@"\<img src=x onerror=alert(1)\>", markdown, StringComparison.Ordinal);

        // The link-reference definition an attacker would need to weaponise "[bot]" cannot form.
        Assert.DoesNotContain("[bot]: https://evil.example", markdown, StringComparison.Ordinal);
    }

    private static PullRequestReportBuilder CreateBuilder(DateTimeOffset now) => TestSupport.CreateBuilder(now);
}
