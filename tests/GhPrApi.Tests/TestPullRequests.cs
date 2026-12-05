using GhPrApi.GitHub;

namespace GhPrApi.Tests;

/// <summary>
/// One open pull request: #1 in ivuorinen/example, titled "Add feature", by the human
/// ivuorinen, awaiting review, mergeable, with one passing required check. A test sets the
/// fields it is about with a <c>with</c> expression.
/// </summary>
internal static class TestPullRequests
{
    public static GitHubPullRequest Create() => Create(number: 1);

    public static GitHubPullRequest Create(int number) => Create("ivuorinen/example", number);

    public static GitHubPullRequest Create(string repositoryNameWithOwner, int number)
    {
        var ownerAndRepo = repositoryNameWithOwner.Split('/', 2, StringSplitOptions.TrimEntries);
        var owner = ownerAndRepo.Length > 0 ? ownerAndRepo[0] : "ivuorinen";
        var repo = ownerAndRepo.Length > 1 ? ownerAndRepo[1] : "example";

        return new GitHubPullRequest(
            Id: $"PR_{number}",
            RepositoryNameWithOwner: repositoryNameWithOwner,
            RepositoryOwner: owner,
            RepositoryName: repo,
            Number: number,
            Title: "Add feature",
            Url: new Uri($"https://github.com/{repositoryNameWithOwner}/pull/{number}", UriKind.Absolute),
            CreatedAt: new DateTimeOffset(2026, 7, 6, 10, 0, 0, TimeSpan.Zero),
            IsDraft: false,
            ReviewDecision: "REVIEW_REQUIRED",
            MergeStateStatus: "CLEAN",
            Mergeable: "MERGEABLE",
            HeadRefName: "feature/example",
            HeadRefOid: "sha-default",
            BaseRefName: "main",
            Author: new GitHubActor("ivuorinen", "User"),
            Labels: [],
            StatusDetails: new GitHubPullRequestStatusDetails(
                [new GitHubStatusCheck("CheckRun", "build", "COMPLETED", "SUCCESS", State: null, IsRequired: true)],
                ["build"],
                RequiresStatusChecks: true));
    }
}
