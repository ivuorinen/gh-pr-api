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
        // The titles go first: a single dependency's "from X to Y" is exact, while the multi-<digest>
        // branch also matches a dependency named multi at a version of ten hex digits. The branch
        // still catches a several-dependency PR whose title was edited.
        var headRefName = pullRequest.HeadRefName.Trim();
        if (DependabotBranchRegex().IsMatch(headRefName))
        {
            if (GroupedBumpTitleRegex().IsMatch(pullRequest.Title))
            {
                return new DependencyDetection(NormalizedValues.Dependency.MultipleDependencies, "high");
            }

            var titled = MatchDependency(BumpDependencyTitleRegex(), pullRequest.Title);
            if (titled is not null)
            {
                return new DependencyDetection(titled, "high");
            }

            if (DependabotMultiBranchRegex().IsMatch(headRefName))
            {
                return new DependencyDetection(NormalizedValues.Dependency.MultipleDependencies, "high");
            }
        }

        var branchCandidate = DetectFromBranchName(pullRequest.HeadRefName, pullRequest.Title);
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

    private static string? DetectFromBranchName(string branchName, string title)
    {
        var normalized = branchName.Trim();

        var dependabotMatch = DependabotBranchRegex().Match(normalized);
        if (dependabotMatch.Success)
        {
            var dependency = DependabotDependency(
                dependabotMatch.Groups["ecosystem"].Value,
                dependabotMatch.Groups["dependency"].Value.Split('/'));

            // The version can be a bare number here ("node-20", "checkout-5").
            return NameOrNull(DependabotVersionSuffixRegex().Replace(Spell(dependency), string.Empty));
        }

        var renovateMatch = RenovateBranchRegex().Match(normalized);
        if (renovateMatch.Success)
        {
            // A single dependency's branch ends in the version it updates to, written with a dot
            // ("-0.x" by default, "-10.0.0"). It comes off, and a leading "pin-" stays, as part of
            // the name. A group's branch has no version, and Renovate puts the update type in
            // front of its slug ("major-react-monorepo"). That comes off instead, and a trailing
            // number stays, as part of the slug ("widget-2"). Telling the two apart by whether any
            // trailing number came off read "major-widget-2" as "major-widget".
            var name = Spell(renovateMatch.Groups["dependency"].Value);

            // Some single-dependency branches end in a tag or a word instead of a version, which
            // the branch alone cannot tell from a group's slug: a Docker digest update's is
            // <image>-<tag> ("node-20", against a group's "widget-2"), and a digest, rollback or
            // replacement update's ends in that word ("lodash-rollback", against a group named
            // "tools rollback", whose update-type prefix has to come off instead). The title
            // names the update, so exactly the suffix it names comes off.
            var titledSuffix = RenovateTitledSuffix(title);
            if (titledSuffix is not null && name.EndsWith(titledSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return NameOrNull(name[..^titledSuffix.Length]);
            }

            var unversioned = RenovateVersionSuffixRegex().Replace(name, string.Empty);
            return NameOrNull(unversioned.Length != name.Length
                ? unversioned
                : RenovateUpdateTypeRegex().Replace(name, string.Empty));
        }

        return null;
    }

    /// <summary>
    /// The suffix a Renovate title says its branch ends in, or null when the title names none.
    /// </summary>
    /// <remarks>
    /// Renovate's default titles: "update node:20 docker digest to 5c2c5e1" for a Docker digest
    /// (branch node-20), "update actions/checkout digest to 5c2c5e1" for any other digest
    /// (actions-checkout-digest), "roll back dependency lodash to 4.17.20" (lodash-rollback) and
    /// "replace dependency request with ..." (request-replacement). A group's title names the
    /// group instead ("update tools rollback to v2 (major)"), so a slug ending in one of those
    /// words keeps it, prefixed or not. A group named "tools digest" whose own update is a
    /// digest has a single digest's title ("update tools digest to 5c2c5e1") and loses the
    /// word there. A title edited out of these forms leaves the suffix on.
    /// </remarks>
    private static string? RenovateTitledSuffix(string title)
    {
        var dockerDigest = RenovateDockerDigestTitleRegex().Match(title);
        if (dockerDigest.Success)
        {
            return $"-{Spell(dockerDigest.Groups["tag"].Value)}";
        }

        var update = RenovateUpdateTitleRegex().Match(title);
        if (update.Groups["digest"].Success)
        {
            return "-digest";
        }

        if (update.Groups["rollback"].Success)
        {
            return "-rollback";
        }

        return update.Groups["replacement"].Success ? "-replacement" : null;
    }

    /// <summary>
    /// The dependency in a Dependabot branch, without the manifest directory in front of it.
    /// </summary>
    /// <remarks>
    /// The branch is dependabot/&lt;ecosystem&gt;/&lt;directory&gt;/&lt;dependency&gt;-&lt;version&gt;,
    /// the directory present only for a manifest outside the root, so a dependency keeps more
    /// than its last segment only where its own name can be told from a directory. A Go module
    /// path starts with a domain ("github.com/foo/bar"), an element with a dot after its first
    /// character, which Go requires of a module path's first element; reduced to "bar", two
    /// modules ending in /bar would share a report name. A manifest directory with such a dot in
    /// its name ("cmd.tools") is taken for the domain and stays in the name. An npm
    /// package keeps its scope ("@types/node"), and a GitHub Action, always owner/name, its owner
    /// ("actions/checkout"). A Docker image in a namespace cannot be told from a directory and
    /// loses its namespace here, which is why Detect reads Dependabot's title first.
    /// </remarks>
    private static string DependabotDependency(string ecosystem, string[] segments)
    {
        if (ecosystem.Equals("go_modules", StringComparison.OrdinalIgnoreCase))
        {
            var module = Array.FindIndex(segments, static segment => segment.IndexOf('.') > 0);
            return string.Join('/', segments[(module >= 0 ? module : segments.Length - 1)..]);
        }

        var keepsOwner = segments.Length > 1
            && (segments[^2].StartsWith('@')
                || ecosystem.Equals("github_actions", StringComparison.OrdinalIgnoreCase));
        return keepsOwner
            ? $"{segments[^2]}/{segments[^1]}"
            : segments[^1];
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

    /// <summary>
    /// The dependency a title names, spelled as a branch's is.
    /// </summary>
    /// <remarks>
    /// A title carries no version and no update type, so nothing else comes off: the branch
    /// strips read "crc-32" as "crc", "@acme/widget-2" as "@acme/widget" and "pin-utils" as
    /// "utils".
    /// </remarks>
    private static string? MatchDependency(Regex regex, string text)
    {
        var match = regex.Match(text);
        return match.Success ? NameOrNull(Spell(match.Groups["dependency"].Value)) : null;
    }

    /// <summary>
    /// A dependency's name spelled the same way whichever branch or title gives it, so that one
    /// dependency reads alike from a Dependabot title and from a Renovate branch and its updates
    /// share a group: quotes off, an encoded slash decoded, underscores as hyphens.
    /// </summary>
    private static string Spell(string candidate) => candidate
        .Trim()
        .Trim('`', '\'', '"')
        .Replace("%2f", "/", StringComparison.OrdinalIgnoreCase)
        .Replace("_", "-", StringComparison.Ordinal);

    private static string? NameOrNull(string name)
    {
        var value = name.Trim('-', '/', ' ');
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [GeneratedRegex("^dependabot/(?<ecosystem>[^/]+)/(?<dependency>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependabotBranchRegex();

    // Dependabot's branch for a PR that updates several dependencies ends in multi-<digest>, the
    // first 10 hex digits of an MD5 over the dependencies. Exactly 10, so a single dependency
    // named multi at a short version ("acme/multi-5") is not read as several. One whose version
    // is itself 10 hex digits still is, once its title no longer names it: Detect reads the
    // title first.
    [GeneratedRegex("^dependabot/.+/multi-[0-9a-f]{10}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependabotMultiBranchRegex();

    // Dependabot's titles for several dependencies: "Bump a and b", "Bump a, b and c", and a
    // grouped update's "Bump the <group> group ...".
    [GeneratedRegex(@"\bbump (?:the \S+ group\b|\S+(?:, \S+)* and \S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupedBumpTitleRegex();

    [GeneratedRegex("^renovate/(?<dependency>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateBranchRegex();

    // Renovate's title for a Docker digest update, "<image>:<tag> Docker digest" by default; the
    // tag is what its branch ends in.
    [GeneratedRegex(@":(?<tag>\w[\w.-]*) docker digest\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateDockerDigestTitleRegex();

    // Renovate's titles for a digest, rollback and replacement update. A digest's ends in the
    // first 7 hex digits of the new digest, where a group's names a version ("to v2").
    [GeneratedRegex(@"\b(?:(?<digest>digest to [0-9a-f]{7})|(?<rollback>roll back)|(?<replacement>replace))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateUpdateTitleRegex();

    // The update type Renovate puts in front of a group's slug, "major-<N>-" and
    // "minor-<M>.<m>-" included.
    [GeneratedRegex("^(?:major(?:-\\d+)?|minor(?:-\\d+\\.\\d+)?|patch|digest|pin)-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateUpdateTypeRegex();

    [GeneratedRegex("-(?:v?\\d+(?:\\.\\d+)*(?:[.-][a-z0-9]+)?|v?\\d+x|\\d+\\.x|latest)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependabotVersionSuffixRegex();

    // The version Renovate ends a single dependency's branch in, always written with a dot
    // ("-2.x", "-10.0.0"). A trailing bare number or word belongs to a group's slug ("widget-2",
    // "tools-latest"); a Docker tag ("node-latest") comes off only where the title names it.
    [GeneratedRegex("-v?\\d+(?:\\.\\d+)*\\.(?:\\d+|x)(?:[.-][a-z0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenovateVersionSuffixRegex();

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
