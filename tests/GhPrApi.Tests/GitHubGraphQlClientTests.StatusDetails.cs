using System.Text.Json;
using Xunit;

namespace GhPrApi.Tests;

// GetPullRequestStatusDetailsAsync's tests. The listing's, and the fakes both share, are in
// GitHubGraphQlClientTests.cs.
public sealed partial class GitHubGraphQlClientTests
{
    [Fact]
    public async Task GetPullRequestStatusDetailsAsync_maps_check_runs_and_status_contexts()
    {
        // CheckRun carries `name`, StatusContext carries `context`, and a node with neither is
        // unusable. Nothing covered this mapping before.
        const string response = """
            {
                "data": {
                    "repository": {
                        "ref": { "branchProtectionRule": null },
                        "pullRequest": {
                            "statusCheckRollup": {
                                "contexts": {
                                    "nodes": [
                                        { "__typename": "CheckRun", "name": "build", "status": "COMPLETED", "conclusion": "SUCCESS", "isRequired": true },
                                        { "__typename": "StatusContext", "context": "legacy/ci", "state": "SUCCESS", "isRequired": false },
                                        { "__typename": "CheckRun", "name": "", "status": "COMPLETED", "conclusion": "SUCCESS", "isRequired": true }
                                    ]
                                }
                            }
                        }
                    }
                }
            }
            """;
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(response));
        var client = CreateClient(handler);

        var details = await client.GetPullRequestStatusDetailsAsync(TestPullRequests.Create(), CancellationToken.None);

        Assert.Equal(["build", "legacy/ci"], details.StatusChecks.Select(static check => check.DisplayName));
        Assert.True(details.StatusChecks[0].IsRequired);
        Assert.False(details.StatusChecks[1].IsRequired);
    }

    [Fact]
    public async Task GetPullRequestStatusDetailsAsync_merges_both_required_check_sources()
    {
        // GitHub populates requiredStatusCheckContexts (strings) or requiredStatusChecks
        // (objects) depending on how the rule was created, and casing between them is not
        // guaranteed. Both feed one case-insensitive set.
        const string response = """
            {
                "data": {
                    "repository": {
                        "ref": {
                            "branchProtectionRule": {
                                "requiresStatusChecks": true,
                                "requiredStatusCheckContexts": ["Build"],
                                "requiredStatusChecks": [ { "context": "build" }, { "context": "test" } ]
                            }
                        },
                        "pullRequest": { "statusCheckRollup": null }
                    }
                }
            }
            """;
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(response));
        var client = CreateClient(handler);

        var details = await client.GetPullRequestStatusDetailsAsync(TestPullRequests.Create(), CancellationToken.None);

        Assert.True(details.RequiresStatusChecks);
        Assert.Equal(2, details.RequiredStatusCheckNames.Count);
        Assert.Contains("test", details.RequiredStatusCheckNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetPullRequestStatusDetailsAsync_handles_a_repository_with_no_branch_protection()
    {
        const string response = """
            {
                "data": {
                    "repository": {
                        "ref": null,
                        "pullRequest": { "statusCheckRollup": { "contexts": { "nodes": [] } } }
                    }
                }
            }
            """;
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(response));
        var client = CreateClient(handler);

        var details = await client.GetPullRequestStatusDetailsAsync(TestPullRequests.Create(), CancellationToken.None);

        Assert.False(details.RequiresStatusChecks);
        Assert.Empty(details.RequiredStatusCheckNames);
        Assert.Empty(details.StatusChecks);
    }

    [Fact]
    public async Task GetPullRequestStatusDetailsAsync_reports_when_more_checks_exist_than_were_read()
    {
        // The context limit cannot exceed GitHub's page size of 100, so a PR with more checks is
        // always read in part. The query has to ask whether it was, or nothing downstream knows.
        const string response = """
            {
                "data": {
                    "repository": {
                        "ref": null,
                        "pullRequest": {
                            "statusCheckRollup": {
                                "contexts": { "pageInfo": { "hasNextPage": true }, "nodes": [] }
                            }
                        }
                    }
                }
            }
            """;
        string? query = null;
        var handler = new FakeHttpMessageHandler(body =>
        {
            using var request = JsonDocument.Parse(body);
            query = request.RootElement.GetProperty("query").GetString();
            return JsonResponse(response);
        });
        var client = CreateClient(handler);

        var details = await client.GetPullRequestStatusDetailsAsync(TestPullRequests.Create(), CancellationToken.None);

        Assert.True(details.ChecksTruncated);
        Assert.Matches(@"contexts\(first: \$contextLimit\) \{\s+pageInfo \{\s+hasNextPage", query);
    }
}
