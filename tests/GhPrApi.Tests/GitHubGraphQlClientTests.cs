using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhPrApi.GitHub;
using GhPrApi.Options;
using GhPrApi.Services;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;

namespace GhPrApi.Tests;

public sealed class GitHubGraphQlClientTests
{
    // GitHub's GraphQL API statically rejects queries requesting more than 500,000 possible
    // nodes -- this is a hard ceiling guard, not a performance guarantee (GitHub's backend can
    // still time out executing a query well under this limit; that can only be observed against
    // the real API, not asserted here). Reads MaxRepositoryPageSize and the labels(first: N)
    // clause from the live client/query instead of duplicating the numbers, so this can't
    // silently go stale the way it did once already (labels(first: 50), 510,100 nodes).
    [Fact]
    public void OpenPullRequestsQuery_worst_case_node_count_stays_under_githubs_500000_limit()
    {
        const int maxPrLimit = 100; // GitHub:PullRequestLimitPerRepository's validated max (Program.cs)

        var maxRepoPageSizeField = typeof(GitHubGraphQlClient).GetField("MaxRepositoryPageSize", BindingFlags.NonPublic | BindingFlags.Static);
        var maxRepoPageSize = Assert.IsType<int>(maxRepoPageSizeField?.GetValue(null));

        var queryField = typeof(GitHubGraphQlClient).GetField("OpenPullRequestsQuery", BindingFlags.NonPublic | BindingFlags.Static);
        var query = Assert.IsType<string>(queryField?.GetValue(null));
        var labelsMatch = Regex.Match(query, @"labels\(first:\s*(\d+)\)");
        Assert.True(labelsMatch.Success, "Expected to find a labels(first: N) clause in OpenPullRequestsQuery.");
        var labelsLimit = int.Parse(labelsMatch.Groups[1].Value);

        var worstCaseNodeCount = maxRepoPageSize
            + (maxRepoPageSize * maxPrLimit)
            + (maxRepoPageSize * maxPrLimit * labelsLimit);

        Assert.True(
            worstCaseNodeCount <= 500_000,
            $"OpenPullRequestsQuery can request {worstCaseNodeCount} nodes at max page sizes, exceeding GitHub's 500,000 limit.");
    }

    private const string SinglePageResponse = """
        {
            "data": {
                "repositoryOwner": {
                    "repositories": {
                        "pageInfo": { "hasNextPage": false, "endCursor": null },
                        "nodes": [
                            {
                                "name": "example",
                                "nameWithOwner": "ivuorinen/example",
                                "owner": { "login": "ivuorinen" },
                                "pullRequests": {
                                    "pageInfo": { "hasNextPage": false },
                                    "nodes": [
                                        {
                                            "id": "PR_1",
                                            "number": 1,
                                            "title": "Add feature",
                                            "url": "https://github.com/ivuorinen/example/pull/1",
                                            "createdAt": "2026-07-06T10:00:00Z",
                                            "isDraft": false,
                                            "reviewDecision": null,
                                            "mergeStateStatus": "CLEAN",
                                            "mergeable": "MERGEABLE",
                                            "headRefName": "feature/example",
                                            "headRefOid": "abc123def456",
                                            "baseRefName": "main",
                                            "author": { "login": "ivuorinen", "__typename": "User" },
                                            "labels": { "nodes": [] }
                                        }
                                    ]
                                }
                            }
                        ]
                    }
                }
            }
        }
        """;

    [Fact]
    public async Task GetOpenPullRequestsAsync_maps_a_single_page_with_no_truncation()
    {
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(SinglePageResponse));
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        var result = await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        var pullRequest = Assert.Single(result.PullRequests);
        Assert.Equal("ivuorinen/example#1", $"{pullRequest.RepositoryNameWithOwner}#{pullRequest.Number}");
        Assert.False(result.Truncated);
        Assert.True(healthState.IsHealthy);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_maps_the_head_commit_sha()
    {
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(SinglePageResponse));
        var client = CreateClient(handler);

        var result = await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        var pullRequest = Assert.Single(result.PullRequests);
        Assert.Equal("abc123def456", pullRequest.HeadRefOid);
    }

    [Fact]
    public void OpenPullRequestsQuery_requests_headRefOid()
    {
        var queryField = typeof(GitHubGraphQlClient).GetField(
            "OpenPullRequestsQuery",
            BindingFlags.NonPublic | BindingFlags.Static);
        var query = Assert.IsType<string>(queryField?.GetValue(null));

        Assert.Contains("headRefOid", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_stitches_together_multiple_repository_pages()
    {
        var page1 = RepositoryPageResponse("repo-1", hasNextPage: true, endCursor: "cursor-1");
        var page2 = RepositoryPageResponse("repo-2", hasNextPage: false, endCursor: null);
        var handler = new FakeHttpMessageHandler((_, callIndex) => JsonResponse(callIndex == 1 ? page1 : page2));
        var client = CreateClient(handler);

        var result = await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        Assert.Equal(2, handler.CallCount);
        Assert.Equal(["ivuorinen/repo-1", "ivuorinen/repo-2"], result.PullRequests.Select(static pr => pr.RepositoryNameWithOwner));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_is_truncated_when_a_repository_has_more_prs_than_the_per_repo_limit()
    {
        var response = RepositoryPageResponse("example", hasNextPage: false, endCursor: null, prHasNextPage: true);
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(response));
        var client = CreateClient(handler);

        var result = await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_is_truncated_when_the_repository_limit_is_hit_before_the_last_page()
    {
        var page = RepositoryPageResponse("example", hasNextPage: true, endCursor: "cursor-1");
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(page));
        var client = CreateClient(handler, repositoryLimit: 1);

        var result = await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        Assert.True(result.Truncated);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_throws_and_marks_unhealthy_on_non_success_http_status()
    {
        var handler = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom", Encoding.UTF8, "text/plain"),
        });
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        await Assert.ThrowsAsync<GitHubQueryException>(() => client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None));

        Assert.False(healthState.IsHealthy);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_throws_and_marks_unhealthy_on_graphql_errors()
    {
        const string errorResponse = """{ "data": null, "errors": [ { "message": "not found" } ] }""";
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(errorResponse));
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        await Assert.ThrowsAsync<GitHubQueryException>(() => client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None));

        Assert.False(healthState.IsHealthy);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(TimeoutRejectedException))]
    [InlineData(typeof(BrokenCircuitException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task GetOpenPullRequestsAsync_translates_transport_failures_and_marks_unhealthy(Type exceptionType)
    {
        // What the socket layer and the standard resilience handler throw once the retry budget
        // is spent. Escaping as themselves, they bypassed every GitHubQueryException handler: one
        // PR's timeout failed the whole report, and readiness kept reporting GitHub reachable.
        // A TaskCanceledException the caller did not ask for is HttpClient.Timeout firing.
        var handler = new FakeHttpMessageHandler((_, _) => throw (Exception)Activator.CreateInstance(exceptionType)!);
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        var exception = await Assert.ThrowsAsync<GitHubQueryException>(
            () => client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None));

        Assert.IsType(exceptionType, exception.InnerException);
        Assert.False(healthState.IsHealthy);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_throws_and_marks_unhealthy_on_a_body_that_is_not_json()
    {
        // An intermediary answering 200 with an HTML error page is GitHub being unreachable, not
        // a bug in this service, and must surface the same way as any other upstream failure.
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse("<html>bad gateway</html>"));
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        var exception = await Assert.ThrowsAsync<GitHubQueryException>(
            () => client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None));

        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
        Assert.False(healthState.IsHealthy);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_lets_caller_cancellation_propagate_without_marking_unhealthy()
    {
        // A client that disconnects cancels its request token. That is not GitHub failing, so it
        // is neither wrapped nor allowed to flip readiness to "unreachable".
        using var cancellation = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        var healthState = new GitHubApiHealthState();
        var client = CreateClient(handler, healthState);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetOpenPullRequestsAsync("ivuorinen", cancellation.Token));

        Assert.True(healthState.IsHealthy);
    }

    [Fact]
    public async Task A_transport_failure_on_one_pr_status_leaves_that_pr_unresolved_instead_of_failing_the_report()
    {
        // The end-to-end path the translation exists for: the real client behind the real report
        // service. Before it, the HttpRequestException escaped the service's per-PR
        // GitHubQueryException handler and failed the report for every PR.
        const string emptyStatusResponse = """
            {
                "data": {
                    "repository": {
                        "ref": null,
                        "pullRequest": { "statusCheckRollup": { "contexts": { "nodes": [] } } }
                    }
                }
            }
            """;
        var handler = new FakeHttpMessageHandler(body =>
        {
            if (body.Contains("query OpenPullRequests", StringComparison.Ordinal))
            {
                return JsonResponse(body.Contains("\"c1\"", StringComparison.Ordinal)
                    ? RepositoryPageResponse("beta", hasNextPage: false, endCursor: null)
                    : RepositoryPageResponse("alpha", hasNextPage: true, endCursor: "c1"));
            }

            if (body.Contains("\"beta\"", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }

            return JsonResponse(emptyStatusResponse);
        });
        var services = new ServiceCollection();
        services.AddHybridCache();
        var service = new PullRequestReportService(
            CreateClient(handler),
            TestSupport.CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero)),
            services.BuildServiceProvider().GetRequiredService<HybridCache>(),
            new CiNormalizer(),
            new FakeOptionsMonitor<GitHubOptions>(new GitHubOptions { Owner = "ivuorinen", StatusCacheTtlSeconds = 30 }),
            NullLogger<PullRequestReportService>.Instance);

        var report = await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(2, report.TotalCount);
        Assert.True(report.Degraded);
        Assert.Equal(["ivuorinen/beta#1"], report.Unresolved);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_recovers_health_state_after_a_subsequent_success()
    {
        var healthState = new GitHubApiHealthState();
        healthState.RecordFailure();
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(SinglePageResponse));
        var client = CreateClient(handler, healthState);

        await client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None);

        Assert.True(healthState.IsHealthy);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_throws_when_the_owner_does_not_exist()
    {
        // GitHub answers an unknown login with a null repositoryOwner, HTTP 200 and no errors
        // array. Reporting that as an empty result made a misspelled GitHub:Owner permanently
        // indistinguishable from "this account has no open PRs".
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse("""{ "data": { "repositoryOwner": null } }"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<GitHubQueryException>(
            () => client.GetOpenPullRequestsAsync("ivuorinnen", CancellationToken.None));

        Assert.Contains("ivuorinnen", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetOpenPullRequestsAsync_throws_before_calling_github_when_no_token_is_configured()
    {
        var handler = new FakeHttpMessageHandler((_, _) => JsonResponse(SinglePageResponse));
        var client = CreateClient(handler, token: "");

        await Assert.ThrowsAsync<GitHubQueryException>(
            () => client.GetOpenPullRequestsAsync("ivuorinen", CancellationToken.None));

        Assert.Equal(0, handler.CallCount);
    }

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

    private static string RepositoryPageResponse(string repoName, bool hasNextPage, string? endCursor, bool prHasNextPage = false) => $$"""
        {
            "data": {
                "repositoryOwner": {
                    "repositories": {
                        "pageInfo": { "hasNextPage": {{(hasNextPage ? "true" : "false")}}, "endCursor": {{(endCursor is null ? "null" : $"\"{endCursor}\"")}} },
                        "nodes": [
                            {
                                "name": "{{repoName}}",
                                "nameWithOwner": "ivuorinen/{{repoName}}",
                                "owner": { "login": "ivuorinen" },
                                "pullRequests": {
                                    "pageInfo": { "hasNextPage": {{(prHasNextPage ? "true" : "false")}} },
                                    "nodes": [
                                        {
                                            "id": "PR_{{repoName}}",
                                            "number": 1,
                                            "title": "Add feature",
                                            "url": "https://github.com/ivuorinen/{{repoName}}/pull/1",
                                            "createdAt": "2026-07-06T10:00:00Z",
                                            "isDraft": false,
                                            "reviewDecision": null,
                                            "mergeStateStatus": "CLEAN",
                                            "mergeable": "MERGEABLE",
                                            "headRefName": "feature/example",
                                            "headRefOid": "abc123def456",
                                            "baseRefName": "main",
                                            "author": { "login": "ivuorinen", "__typename": "User" },
                                            "labels": { "nodes": [] }
                                        }
                                    ]
                                }
                            }
                        ]
                    }
                }
            }
        }
        """;

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static GitHubGraphQlClient CreateClient(
        FakeHttpMessageHandler handler,
        GitHubApiHealthState? healthState = null,
        int repositoryLimit = 1000,
        int pullRequestLimitPerRepository = 100,
        string? token = "test-token")
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/graphql") };
        var options = new FakeOptionsMonitor<GitHubOptions>(new GitHubOptions
        {
            Owner = "ivuorinen",
            Token = token,
            RepositoryLimit = repositoryLimit,
            PullRequestLimitPerRepository = pullRequestLimitPerRepository,
            StatusCheckLimitPerPullRequest = 100,
        });

        return new GitHubGraphQlClient(httpClient, options, NullLogger<GitHubGraphQlClient>.Instance, healthState ?? new GitHubApiHealthState());
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage>? _responder;
        private readonly Func<string, HttpResponseMessage>? _bodyResponder;
        private int _callCount;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        /// <summary>
        /// Answers from the request body. Status requests run concurrently, so the call index
        /// cannot tell them apart; the body names the repository each one is for.
        /// </summary>
        public FakeHttpMessageHandler(Func<string, HttpResponseMessage> bodyResponder)
        {
            _bodyResponder = bodyResponder;
        }

        public int CallCount => _callCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var callIndex = Interlocked.Increment(ref _callCount);

            if (_bodyResponder is not null)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                return _bodyResponder(body);
            }

            return _responder!(request, callIndex);
        }
    }
}
