using GhPrApi.GitHub;

namespace GhPrApi.Services;

public sealed class RobotDetector
{
    // Login substrings, the fallback for automation that does not author as a GitHub App. No
    // "[bot]" entry: the GraphQL API returns bot logins without the suffix the REST API shows,
    // and bots are caught by their Bot type below anyway.
    private static readonly string[] KnownRobotIndicators =
    [
        "dependabot",
        "renovate",
        "github-actions",
        "mergify",
        "pre-commit-ci",
    ];

    public bool IsRobot(GitHubPullRequest pullRequest)
    {
        var author = pullRequest.Author;
        if (author is null)
        {
            return false;
        }

        if (author.TypeName.Equals("Bot", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return KnownRobotIndicators.Any(indicator =>
            author.Login.Contains(indicator, StringComparison.OrdinalIgnoreCase));
    }
}
