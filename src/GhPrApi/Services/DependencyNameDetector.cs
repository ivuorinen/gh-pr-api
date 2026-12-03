using System.Text.RegularExpressions;
using GhPrApi.GitHub;
using GhPrApi.Models;

namespace GhPrApi.Services;

public sealed partial class DependencyNameDetector
{
    public DependencyDetection Detect(GitHubPullRequest pullRequest, bool isRobot)
    {
        if (!isRobot)
        {
            return DependencyDetection.None;
        }

        if (IsMultiDependencyPullRequest(pullRequest))
        {
            return new DependencyDetection(NormalizedValues.Dependency.MultipleDependencies, "high");
        }

        // Dependabot's title names the dependency exactly ("Bump <dependency> from X to Y"). Its
        // branch puts the manifest directory in front of the name, which only the fallback below
        // has to strip, and cannot always strip correctly. Its several-dependency PRs are told
        // apart by their branch or title here, where no other bot's "Bump ... and ..." can match.
        var headRefName = pullRequest.HeadRefName.Trim();
        if (DependabotBranchRegex().IsMatch(headRefName))
        {
            if (DependabotMultiBranchRegex().IsMatch(headRefName) || GroupedBumpTitleRegex().IsMatch(pullRequest.Title))
            {
                return new DependencyDetection(NormalizedValues.Dependency.MultipleDependencies, "high");
            }

            var titled = MatchDependency(BumpDependencyTitleRegex(), pullRequest.Title);
            if (titled is not null)
            {
                return new DependencyDetection(titled, "high");
            }
        }

        var branchCandidate = DetectFromBranchName(pullRequest.HeadRefName);
        if (!string.IsNullOrWhiteSpace(branchCandidate))
        {
            return new DependencyDetection(branchCandidate, "high");
        }

        var titleCandidate = DetectFromTitle(pullRequest.Title);
        if (!string.IsNullOrWhiteSpace(titleCandidate))
        {
            return new DependencyDetection(titleCandidate, "medium");
        }

        return new DependencyDetection(NormalizedValues.Dependency.OtherRobotPullRequests, "low");
    }

    private static bool IsMultiDependencyPullRequest(GitHubPullRequest pullRequest)
    {
        var text = $"{pullRequest.Title} {pullRequest.HeadRefName}";
        return text.Contains("multiple dependencies", StringComparison.OrdinalIgnoreCase)
            || text.Contains("update all", StringComparison.OrdinalIgnoreCase)
            || text.Contains("update dependencies", StringComparison.OrdinalIgnoreCase)
            || text.Contains("lock file maintenance", StringComparison.OrdinalIgnoreCase)
            || text.Contains("lockfile maintenance", StringComparison.OrdinalIgnoreCase);
    }

    private static string? DetectFromBranchName(string branchName)
    {
        var normalized = branchName.Trim();

        var dependabotMatch = DependabotBranchRegex().Match(normalized);
        if (dependabotMatch.Success)
        {
            // dependabot/<ecosystem>/<directory>/<dependency>-<version>, the directory present
            // only for a manifest outside the root. Keep the last segment, plus its npm scope
            // ("@types/node") or, for a GitHub Action, which is always owner/name, its owner
            // ("actions/checkout"). Another ecosystem's owner/name dependency, such as a Go module
            // or a Docker image in a namespace, cannot be told from a directory and loses its
            // owner here, which is why Detect reads Dependabot's title first.
            var segments = dependabotMatch.Groups["dependency"].Value.Split('/');
            var keepsOwner = segments.Length > 1
                && (segments[^2].StartsWith('@')
                    || dependabotMatch.Groups["ecosystem"].Value.Equals("github_actions", StringComparison.OrdinalIgnoreCase));
            var dependency = keepsOwner
                ? $"{segments[^2]}/{segments[^1]}"
                : segments[^1];
            return NormalizeDependencyCandidate(dependency, fromBranch: true);
        }

        var renovateMatch = RenovateBranchRegex().Match(normalized);
        if (renovateMatch.Success)
        {
            return NormalizeDependencyCandidate(renovateMatch.Groups["dependency"].Value, fromBranch: true);
        }

        return null;
    }

    private static string? DetectFromTitle(string title)
    {
        foreach (var regex in new[] { UpdateDependencyTitleRegex(), BumpDependencyTitleRegex(), BacktickDependencyTitleRegex() })
        {
            var candidate = MatchDependency(regex, title);
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? MatchDependency(Regex regex, string text)
    {
        var match = regex.Match(text);
        return match.Success
            ? NormalizeDependencyCandidate(match.Groups["dependency"].Value, fromBranch: false)
            : null;
    }

    /// <summary>
    /// The name a branch or a title gives, spelled the same way for both, so that one dependency
    /// reads alike from a Dependabot title and from a Renovate branch and its updates share a
    /// group.
    /// </summary>
    /// <param name="candidate">The name as the branch or title gives it.</param>
    /// <param name="fromBranch">
    /// True for a branch name. A single dependency's branch ends in the version it updates to,
    /// which comes off. A Renovate group's branch carries no version, and Renovate puts the update
    /// type in front of the group's slug ("major-react-monorepo"), which comes off instead. False
    /// for a name taken from a title, which carries neither: stripping them there read "crc-32" as
    /// "crc", "@acme/widget-2" as "@acme/widget" and "pin-utils" as "utils".
    /// </param>
    private static string? NormalizeDependencyCandidate(string candidate, bool fromBranch)
    {
        var value = candidate.Trim().Trim('`', '\'', '"');
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Replace("%2f", "/", StringComparison.OrdinalIgnoreCase);
        value = value.Replace("_", "-", StringComparison.Ordinal);
        if (fromBranch)
        {
            // Only one of the two applies: stripping the update type from a versioned branch
            // read the dependency "pin-utils" as "utils".
            var unversioned = VersionSuffixRegex().Replace(value, string.Empty);
            value = unversioned.Length == value.Length
                ? KnownRenovatePrefixRegex().Replace(value, string.Empty)
                : unversioned;
        }

        value = value.Trim('-', '/', ' ');

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [GeneratedRegex("^dependabot/(?<ecosystem>[^/]+)/(?<dependency>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependabotBranchRegex();

    // Dependabot's branch for a PR that updates several dependencies ends in multi-<hash>.
    [GeneratedRegex("^dependabot/.+/multi-[0-9a-f]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependabotMultiBranchRegex();

    // Dependabot's titles for several dependencies: "Bump a and b", "Bump a, b and c", and a
    // grouped update's "Bump the <group> group ...".
    [GeneratedRegex(@"\bbump (?:the \S+ group\b|\S+(?:, \S+)* and \S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupedBumpTitleRegex();

    [GeneratedRegex("^renovate/(?<dependency>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateBranchRegex();

    [GeneratedRegex("^(major|minor|patch|digest|pin)-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownRenovatePrefixRegex();

    [GeneratedRegex("-(?:v?\\d+(?:\\.\\d+)*(?:[.-][a-z0-9]+)?|v?\\d+x|\\d+\\.x|latest)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffixRegex();

    [GeneratedRegex("(?:update|upgrade) (?:dependency )?(?<dependency>@?[a-z0-9][a-z0-9._/@-]+) (?:to|from)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UpdateDependencyTitleRegex();

    [GeneratedRegex("bump (?<dependency>@?[a-z0-9][a-z0-9._/@-]+) from", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BumpDependencyTitleRegex();

    [GeneratedRegex("`(?<dependency>@?[a-z0-9][a-z0-9._/@-]+)`", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BacktickDependencyTitleRegex();
}

public sealed record DependencyDetection(string? Name, string? Confidence)
{
    public static DependencyDetection None { get; } = new(null, null);
}
