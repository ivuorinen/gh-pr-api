using GhPrApi.Models;
using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class DependencyNameDetectorTests
{
    private readonly DependencyNameDetector _detector = new();

    [Fact]
    public void Detect_reads_dependabot_dependency_from_branch()
    {
        var pr = TestPullRequests.Create() with
        {
            Title = "Bump actions/checkout from 4 to 5",
            Author = new("dependabot[bot]", "Bot"),
            HeadRefName = "dependabot/github_actions/actions/checkout-5",
        };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal("actions/checkout", result.Name);
        Assert.Equal("high", result.Confidence);
    }

    // Branches this repository's own Dependabot opened: the manifest lives in src/GhPrApi, so the
    // directory sits between the ecosystem and the name. The title names the package exactly, in
    // the casing a Renovate PR for it groups with case-insensitively.
    [Theory]
    [InlineData("dependabot/nuget/src/GhPrApi/Microsoft.Data.Sqlite-11.0.0", "chore: Bump Microsoft.Data.Sqlite from 10.0.10 to 11.0.0", "Microsoft.Data.Sqlite")]
    [InlineData("dependabot/nuget/src/GhPrApi/Microsoft.Extensions.Caching.Hybrid-11.0.1", "chore: Bump Microsoft.Extensions.Caching.Hybrid from 10.8.0 to 11.0.1", "Microsoft.Extensions.Caching.Hybrid")]
    [InlineData("dependabot/github_actions/acme/multi-5", "Bump acme/multi from 4 to 5", "acme/multi")]
    [InlineData("dependabot/github_actions/acme/multi-2345678901", "Bump acme/multi from 1234567890 to 2345678901", "acme/multi")]
    public void Detect_reads_dependabot_dependency_from_title_not_manifest_directory(string branch, string title, string expected)
    {
        var pr = TestPullRequests.Create() with { Title = title, Author = new("dependabot", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(expected, result.Name);
        Assert.Equal("high", result.Confidence);
    }

    // A title carries no version and no Renovate update type, so neither comes off the name it
    // gives: a trailing "-<digits>" or a leading "pin-" is the name's own. Only the spelling is
    // folded, as it is for a branch.
    [Theory]
    [InlineData("dependabot/npm_and_yarn/crc-32-1.2.2", "Bump crc-32 from 1.2.1 to 1.2.2", "crc-32")]
    [InlineData("dependabot/npm_and_yarn/@acme/widget-2-1.1.0", "Bump @acme/widget-2 from 1.0.0 to 1.1.0", "@acme/widget-2")]
    [InlineData("dependabot/npm_and_yarn/pin-utils-0.1.1", "Bump pin-utils from 0.1.0 to 0.1.1", "pin-utils")]
    [InlineData("deps/crc-32", "Update dependency crc-32 to v2", "crc-32")]
    [InlineData("dependabot/pip/typing_extensions-4.12.0", "Bump typing_extensions from 4.11.0 to 4.12.0", "typing-extensions")]
    public void Detect_takes_a_name_from_a_title_without_the_branch_only_strips(string branch, string title, string expected)
    {
        var pr = TestPullRequests.Create() with { Title = title, Author = new("dependabot", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(expected, result.Name);
    }

    // The report groups PRs across the owner's repositories by name, and one repository can use
    // Dependabot while another uses Renovate. A Dependabot title and a Renovate branch for the same
    // dependency have to give the same name, or its updates split into two groups.
    [Theory]
    [InlineData("dependabot/pip/typing_extensions-4.12.0", "Bump typing_extensions from 4.11.0 to 4.12.0", "renovate/typing_extensions-4.x")]
    [InlineData("dependabot/npm_and_yarn/crc-32-1.2.2", "Bump crc-32 from 1.2.1 to 1.2.2", "renovate/crc-32-1.x")]
    [InlineData("dependabot/npm_and_yarn/pin-utils-0.1.1", "Bump pin-utils from 0.1.0 to 0.1.1", "renovate/pin-utils-0.x")]
    public void Detect_names_a_dependency_alike_from_a_dependabot_title_and_a_renovate_branch(
        string dependabotBranch,
        string dependabotTitle,
        string renovateBranch)
    {
        var dependabot = TestPullRequests.Create() with { Title = dependabotTitle, Author = new("dependabot", "Bot"), HeadRefName = dependabotBranch };
        var renovate = TestPullRequests.Create() with { Title = "chore(deps): update dependency", Author = new("renovate", "Bot"), HeadRefName = renovateBranch };

        Assert.Equal(_detector.Detect(renovate, isRobot: true).Name, _detector.Detect(dependabot, isRobot: true).Name);
    }

    // A single dependency's Renovate branch ends in the version it updates to, which always has a
    // dot ("-0.x", "-10.0.0"); the version comes off and a leading "pin-" stays, as part of the
    // name. A group's branch has no version, and Renovate puts the update type in front of its slug
    // ("major-", "major-<N>-", "minor-<M>.<m>-", "patch-"); that comes off, so a group's updates
    // share one name, and a trailing number or word stays, as part of the slug.
    [Theory]
    [InlineData("renovate/major-react-monorepo", "react-monorepo")]
    [InlineData("renovate/patch-react-monorepo", "react-monorepo")]
    [InlineData("renovate/major-5-react-monorepo", "react-monorepo")]
    [InlineData("renovate/minor-19.1-react-monorepo", "react-monorepo")]
    [InlineData("renovate/react-monorepo", "react-monorepo")]
    [InlineData("renovate/major-widget-2", "widget-2")]
    [InlineData("renovate/widget-2", "widget-2")]
    [InlineData("renovate/major-tools-rollback", "tools-rollback")]
    [InlineData("renovate/tools-rollback", "tools-rollback")]
    [InlineData("renovate/major-tools-latest", "tools-latest")]
    [InlineData("renovate/tools-latest", "tools-latest")]
    [InlineData("renovate/major-tools-2x", "tools-2x")]
    [InlineData("renovate/pin-utils-0.x", "pin-utils")]
    [InlineData("renovate/major-utils-2.x", "major-utils")]
    [InlineData("renovate/eslint-10.0.0", "eslint")]
    public void Detect_tells_a_renovate_group_branch_from_a_single_dependency_one(string branch, string expected)
    {
        var pr = TestPullRequests.Create() with { Title = "chore(deps): update", Author = new("renovate", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(expected, result.Name);
    }

    // A Docker digest update's branch ends in the tag as written, and a digest, rollback or
    // replacement update's in that word, which only the title tells from the end of a group's
    // slug. A pin- in front of the name stays, as it does in front of a version.
    [Theory]
    [InlineData("renovate/node-20", "chore(deps): update node:20 docker digest to 5c2c5e1", "node")]
    [InlineData("renovate/node-20-alpine", "Update node:20-alpine Docker digest to 5c2c5e1", "node")]
    [InlineData("renovate/node-latest", "chore(deps): update node:latest docker digest to 5c2c5e1", "node")]
    [InlineData("renovate/widget-2", "chore(deps): update node:20 docker digest to 5c2c5e1", "widget-2")]
    [InlineData("renovate/actions-checkout-digest", "chore(deps): update actions/checkout digest to 5c2c5e1", "actions-checkout")]
    [InlineData("renovate/pin-utils-digest", "Update pin-utils digest to 5c2c5e1", "pin-utils")]
    [InlineData("renovate/lodash-rollback", "fix(deps): roll back dependency lodash to 4.17.20", "lodash")]
    [InlineData("renovate/request-replacement", "Replace dependency request with request-lite 2.0.0", "request")]
    [InlineData("renovate/major-tools-digest", "chore(deps): update tools digest to v3 (major)", "tools-digest")]
    [InlineData("renovate/major-tools-rollback", "chore(deps): update tools rollback to v2 (major)", "tools-rollback")]
    public void Detect_takes_off_only_the_suffix_a_renovate_title_names(string branch, string title, string expected)
    {
        var pr = TestPullRequests.Create() with { Title = title, Author = new("renovate", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(expected, result.Name);
    }

    // A title that does not name the dependency leaves the branch; its directory has to go.
    [Theory]
    [InlineData("dependabot/nuget/src/GhPrApi/Microsoft.Data.Sqlite-11.0.0", "Microsoft.Data.Sqlite")]
    [InlineData("dependabot/npm_and_yarn/frontend/@types/node-20.1.0", "@types/node")]
    [InlineData("dependabot/npm_and_yarn/@types/node-20.1.0", "@types/node")]
    [InlineData("dependabot/github_actions/actions/checkout-5", "actions/checkout")]
    [InlineData("dependabot/github_actions/.github/actions/setup/actions/checkout-5", "actions/checkout")]
    [InlineData("dependabot/go_modules/github.com/foo/bar-1.2.3", "github.com/foo/bar")]
    [InlineData("dependabot/go_modules/tools/github.com/foo/bar-1.2.3", "github.com/foo/bar")]
    [InlineData("dependabot/go_modules/golang.org/x/net-0.17.0", "golang.org/x/net")]
    [InlineData("dependabot/go_modules/.config/lint/github.com/foo/bar/v2-2.0.1", "github.com/foo/bar/v2")]
    [InlineData("dependabot/github_actions/acme/multi-5", "acme/multi")]
    public void Detect_strips_the_manifest_directory_from_a_dependabot_branch(string branch, string expected)
    {
        var pr = TestPullRequests.Create() with { Title = "chore(deps): dependency update", Author = new("dependabot", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(expected, result.Name);
    }

    [Theory]
    [InlineData("dependabot/nuget/src/GhPrApi/multi-d9716f9d94", "chore: Bump Microsoft.AspNetCore.OpenApi and Microsoft.OpenApi")]
    [InlineData("dependabot/nuget/src/GhPrApi/multi-d9716f9d94", "chore(deps): dependency update")]
    [InlineData("dependabot/npm_and_yarn/frontend/eslint-3f2a1b", "Bump the eslint group in /frontend with 3 updates")]
    [InlineData("dependabot/npm_and_yarn/frontend/a-1.0.0", "Bump a, b and c in /frontend")]
    public void Detect_returns_multiple_dependencies_for_a_dependabot_multi_update(string branch, string title)
    {
        var pr = TestPullRequests.Create() with { Title = title, Author = new("dependabot", "Bot"), HeadRefName = branch };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(NormalizedValues.Dependency.MultipleDependencies, result.Name);
    }

    [Fact]
    public void Detect_does_not_read_another_bots_bump_and_title_as_several_dependencies()
    {
        var pr = TestPullRequests.Create() with
        {
            Title = "Bump version and changelog",
            Author = new("release-bot", "Bot"),
            HeadRefName = "release/1.2.0",
        };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(NormalizedValues.Dependency.OtherRobotPullRequests, result.Name);
    }

    [Fact]
    public void Detect_reads_renovate_dependency_from_branch()
    {
        var pr = TestPullRequests.Create() with
        {
            Title = "chore(deps): update eslint-config-prettier to v10",
            Author = new("renovate[bot]", "Bot"),
            HeadRefName = "renovate/eslint-config-prettier-10.0.0",
        };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal("eslint-config-prettier", result.Name);
        Assert.Equal("high", result.Confidence);
    }

    [Fact]
    public void Detect_returns_multiple_dependencies_for_lockfile_maintenance()
    {
        var pr = TestPullRequests.Create() with
        {
            Title = "chore(deps): lock file maintenance",
            Author = new("renovate[bot]", "Bot"),
            HeadRefName = "renovate/lock-file-maintenance",
        };

        var result = _detector.Detect(pr, isRobot: true);

        Assert.Equal(NormalizedValues.Dependency.MultipleDependencies, result.Name);
        Assert.Equal("high", result.Confidence);
    }

    [Fact]
    public void Detect_returns_none_for_human_pr()
    {
        var pr = TestPullRequests.Create() with
        {
            Title = "Add feature",
            Author = new("ivuorinen", "User"),
            HeadRefName = "feature/example",
        };

        var result = _detector.Detect(pr, isRobot: false);

        Assert.Null(result.Name);
        Assert.Null(result.Confidence);
    }
}
