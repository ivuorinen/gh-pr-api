using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class RobotDetectorTests
{
    private readonly RobotDetector _detector = new();

    // Logins as the GraphQL API returns them: no "[bot]" suffix. The Bot type decides the first
    // row, and the "User" rows reach the login-substring fallback.
    [Theory]
    [InlineData("renovate", "Bot")]
    [InlineData("dependabot", "User")]
    [InlineData("github-actions", "User")]
    public void IsRobot_detects_automation(string login, string typeName)
    {
        var pr = TestPullRequests.Create() with { Author = new(login, typeName) };

        Assert.True(_detector.IsRobot(pr));
    }

    [Fact]
    public void IsRobot_returns_false_for_user()
    {
        var pr = TestPullRequests.Create() with { Author = new("ivuorinen", "User") };

        Assert.False(_detector.IsRobot(pr));
    }
}
