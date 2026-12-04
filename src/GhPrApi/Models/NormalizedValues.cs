namespace GhPrApi.Models;

public static class NormalizedValues
{
    public static class Review
    {
        public static string Approved { get; } = "approved";
        public static string ChangesRequested { get; } = "changes requested";
        public static string AwaitingReview { get; } = "awaiting review";
    }

    public static class Ci
    {
        public static string Passing { get; } = "passing";
        public static string Failing { get; } = "failing";
        public static string Pending { get; } = "pending";

        // The status lookup for this pull request failed. Distinct from Pending, which means
        // GitHub told us checks are still running.
        public static string Unknown { get; } = "unknown";
    }

    public static class Branch
    {
        public static string UpToDate { get; } = "up to date";
        public static string Behind { get; } = "behind";
        public static string Conflict { get; } = "conflict";
        public static string Unknown { get; } = "unknown";
    }

    public static class Prefix
    {
        public static string Security { get; } = "SECURITY";
        public static string Failing { get; } = "FAILING";
        public static string Stale { get; } = "STALE";
        public static string Draft { get; } = "DRAFT";
    }

    public static class Group
    {
        public static string EasyWinsKey { get; } = "easy-wins";
        public static string EasyWinsTitle { get; } = "Easy wins";
        public static string SecurityUpdatesKey { get; } = "security-updates";
        public static string SecurityUpdatesTitle { get; } = "Security updates";
        public static string HumanPullRequestsKey { get; } = "human-prs";
        public static string HumanPullRequestsTitle { get; } = "Human PRs";
        public static string RobotsKey { get; } = "robots";
        public static string RobotsTitle { get; } = "Robots";
    }

    public static class Dependency
    {
        public static string MultipleDependencies { get; } = "Multiple dependencies";
        public static string OtherRobotPullRequests { get; } = "Other robot PRs";
    }
}
