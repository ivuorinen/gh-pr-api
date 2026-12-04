using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhPrApi.GitHub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GhPrApi.Tests;

// Covers what the unit tests cannot: status codes, content types, error bodies, the format
// aliases, owner validation and rate limiting -- i.e. everything README.md promises callers.
// Each test builds its own host so the process-global rate limiter starts with a full window.
public sealed class EndpointTests : IDisposable
{
    private readonly List<string> _cachePaths = [];

    [Theory]
    [InlineData("/api/github/open-pull-requests", "application/json")]
    [InlineData("/api/github/open-pull-requests?format=json", "application/json")]
    [InlineData("/api/github/open-pull-requests?format=markdown", "text/markdown")]
    [InlineData("/api/github/open-pull-requests?format=md", "text/markdown")]
    [InlineData("/api/github/open-pull-requests?format=MARKDOWN", "text/markdown")]
    [InlineData("/api/github/open-pull-requests?format=html", "text/html")]
    [InlineData("/api/github/open-pull-requests.json", "application/json")]
    [InlineData("/api/github/open-pull-requests.html", "text/html")]
    public async Task Supported_formats_return_200_with_the_documented_content_type(string path, string expectedMediaType)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedMediaType, response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("xml")]
    [InlineData("text")]
    [InlineData("markdownn")]
    public async Task Unknown_format_returns_400(string format)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/github/open-pull-requests?format={format}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Format_suffix_routes_ignore_the_format_query_parameter()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var json = await client.GetAsync("/api/github/open-pull-requests.json?format=html", TestContext.Current.CancellationToken);
        var html = await client.GetAsync("/api/github/open-pull-requests.html?format=json", TestContext.Current.CancellationToken);

        Assert.Equal("application/json", json.Content.Headers.ContentType?.MediaType);
        Assert.Equal("text/html", html.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Owner_matching_the_configured_owner_is_accepted()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        // README.md documents ?owner=ivuorinen; it must keep working, case-insensitively.
        var exact = await client.GetAsync("/api/github/open-pull-requests?owner=ivuorinen", TestContext.Current.CancellationToken);
        var mixedCase = await client.GetAsync("/api/github/open-pull-requests?owner=IVUORINEN", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mixedCase.StatusCode);
    }

    [Theory]
    [InlineData("/api/github/open-pull-requests?owner=microsoft")]
    [InlineData("/api/github/open-pull-requests.json?owner=microsoft")]
    [InlineData("/api/github/open-pull-requests.html?owner=microsoft")]
    public async Task Owner_other_than_the_configured_owner_is_rejected_without_calling_github(string path)
    {
        // The regression this guards: an unauthenticated caller could point the operator's
        // GitHub token at an arbitrary account and, with ?refresh=true, drain its quota.
        var gitHub = new FakeGitHubGraphQlClient();
        using var factory = CreateFactory(gitHub);
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, gitHub.CallCount);
    }

    [Fact]
    public async Task Json_reports_503_problem_details_when_github_is_unreachable()
    {
        using var factory = CreateFactory(new FakeGitHubGraphQlClient { Throws = true });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/github/open-pull-requests", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemBody>(TestContext.Current.CancellationToken);
        Assert.Equal("Unable to query GitHub.", problem?.Title);
    }

    [Fact]
    public async Task Markdown_reports_the_exact_documented_error_string_when_github_is_unreachable()
    {
        using var factory = CreateFactory(new FakeGitHubGraphQlClient { Throws = true });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/github/open-pull-requests?format=markdown", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Unable to query GitHub.", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Html_reports_an_error_page_when_github_is_unreachable()
    {
        using var factory = CreateFactory(new FakeGitHubGraphQlClient { Throws = true });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/github/open-pull-requests.html", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Unable to query GitHub.", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenApi_document_generates_and_describes_every_route()
    {
        // Microsoft.AspNetCore.OpenApi declares only Microsoft.OpenApi >= 2.0.0, so the
        // explicit reference that dodges GHSA-v5pm-xwqc-g5wc can drag the runtime across a
        // major version, and the app itself rolls forward onto newer runtimes, whose ApiExplorer
        // the 10.x generator reads. Document generation is where both surface, and it is the one
        // documented endpoint no other test touches.
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var paths = document.GetProperty("paths");
        string[] routes =
        [
            "/api/github/open-pull-requests",
            "/api/github/open-pull-requests.json",
            "/api/github/open-pull-requests.html",
            "/health/live",
            "/health/ready",
        ];
        foreach (var route in routes)
        {
            Assert.True(paths.TryGetProperty(route, out _), $"OpenAPI document is missing {route}.");
        }

        // Each response must declare the bodies the route actually sends. The format-negotiated
        // route sends three per status code, of which its Produces declarations carry one and
        // TextResponseBodies adds the rest; the JSON body keeps the generator's component schema.
        const string negotiated = "/api/github/open-pull-requests";
        Assert.Equal(["application/json", "text/html", "text/markdown"], MediaTypes(paths, negotiated, "200"));
        Assert.Equal(
            "#/components/schemas/PullRequestReport",
            Response(paths, negotiated, "200").GetProperty("content").GetProperty("application/json")
                .GetProperty("schema").GetProperty("$ref").GetString());
        Assert.Equal(["application/problem+json", "text/html", "text/markdown"], MediaTypes(paths, negotiated, "503"));
        Assert.Equal(["application/problem+json"], MediaTypes(paths, "/api/github/open-pull-requests.json", "503"));
        Assert.Equal(["text/html"], MediaTypes(paths, "/api/github/open-pull-requests.html", "503"));
    }

    private static JsonElement Response(JsonElement paths, string route, string statusCode) =>
        paths.GetProperty(route).GetProperty("get").GetProperty("responses").GetProperty(statusCode);

    /// <summary>
    /// The media types one OpenAPI response declares, sorted so the assertion does not depend on
    /// the order the generator emits them in.
    /// </summary>
    private static string[] MediaTypes(JsonElement paths, string route, string statusCode) =>
    [
        .. Response(paths, route, statusCode).GetProperty("content").EnumerateObject()
            .Select(static mediaType => mediaType.Name)
            .Order(StringComparer.Ordinal),
    ];

    [Fact]
    public async Task Degraded_report_is_200_with_the_unresolved_list()
    {
        using var factory = CreateFactory(new FakeGitHubGraphQlClient { FailStatusForNumber = 1 });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/github/open-pull-requests", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body.GetProperty("degraded").GetBoolean());
        Assert.Equal("ivuorinen/example#1", body.GetProperty("unresolved")[0].GetString());
    }

    [Fact]
    public async Task Configured_owner_with_stray_whitespace_still_matches_the_owner_parameter()
    {
        // A GitHub__Owner env var with a trailing newline (a secrets file, a copy-paste) would
        // otherwise fail the endpoint's owner check and mint a distinct cache key.
        using var factory = CreateFactory(configuredOwner: "  ivuorinen\n");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/github/open-pull-requests?owner=ivuorinen", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task App_starts_and_serves_when_the_cache_path_is_unusable()
    {
        // Fail open: the durable cache is an optimisation, never a source of truth. An
        // unmounted or unwritable volume must cost performance, not availability.
        using var factory = CreateFactory(cachePath: "/proc/definitely-not-writable/cache.db");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Liveness_is_ok_even_with_no_token_configured()
    {
        using var factory = CreateFactory(token: "");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_is_503_when_no_token_is_configured()
    {
        using var factory = CreateFactory(token: "");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_stays_200_and_reports_reachability_when_github_is_down()
    {
        // The regression this guards: readiness used to latch 503 on a single upstream
        // failure, and only a served request could clear it -- so an orchestrator honouring
        // that 503 stopped sending the very requests needed to recover. Report, never gate.
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<GitHubApiHealthState>().RecordFailure();

        var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<HealthBody>(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ready", body?.Status);
        Assert.False(body?.GitHubReachable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/markdown")]
    [InlineData("text/html")]
    public async Task Eleventh_request_inside_one_window_is_rate_limited(string? accept)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        if (accept is not null)
        {
            client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        }

        for (var i = 0; i < 10; i++)
        {
            var permitted = await client.GetAsync("/api/github/open-pull-requests", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, permitted.StatusCode);
        }

        var rejected = await client.GetAsync("/api/github/open-pull-requests", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        // The limiter is shared by every caller, so a client retrying blind spends the permits
        // of everyone else. Retry-After turns that storm into a single wait.
        Assert.NotNull(rejected.Headers.RetryAfter);

        // The OpenAPI document declares a ProblemDetails body for the 429, whatever the caller
        // accepts: the 400 and 503 Problem Details ignore Accept too. The limiter itself writes
        // no body, and the ProblemDetails writer declines a text-only Accept.
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(429, problem.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Refresh_has_its_own_far_tighter_budget_than_a_cached_read()
    {
        // ?refresh=true bypasses every cache tier and costs one listing request per 10 repos plus
        // one per open PR. Sharing the cheap path's 10/min budget let an unauthenticated caller
        // spend roughly ten times GitHub's hourly GraphQL allowance and 503 the service for
        // everyone, so the expensive path gets its own partition.
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var firstRefresh = await client.GetAsync("/api/github/open-pull-requests?refresh=true", TestContext.Current.CancellationToken);
        var secondRefresh = await client.GetAsync("/api/github/open-pull-requests?refresh=true", TestContext.Current.CancellationToken);
        var cachedRead = await client.GetAsync("/api/github/open-pull-requests", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, firstRefresh.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, secondRefresh.StatusCode);

        // Separate partitions: exhausting the refresh budget must not lock out cheap reads.
        Assert.Equal(HttpStatusCode.OK, cachedRead.StatusCode);
    }


    [Fact]
    public async Task Health_endpoints_are_not_rate_limited()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < 12; i++)
        {
            var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        FakeGitHubGraphQlClient? gitHub = null,
        string token = "test-token",
        string? cachePath = null,
        string configuredOwner = "ivuorinen")
    {
        var path = cachePath ?? Path.Combine(Path.GetTempPath(), $"ghpr-test-{Guid.NewGuid():N}.db");
        _cachePaths.Add(path);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["GitHub:Owner"] = configuredOwner,
                    ["GitHub:Token"] = token,
                    ["GitHub:CachePath"] = path,
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGitHubGraphQlClient>();
                services.AddSingleton<IGitHubGraphQlClient>(gitHub ?? new FakeGitHubGraphQlClient());
            });
        });
    }

    public void Dispose()
    {
        // Every factory mints its own SQLite file and the app creates it on first use. Without
        // this one run of this class leaves 22 of them behind in the temp directory, forever.
        SqliteConnection.ClearAllPools();

        foreach (var path in _cachePaths)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    private sealed record ProblemBody(string? Title);

    private sealed record HealthBody(string? Status, bool? GitHubReachable);

    private sealed class FakeGitHubGraphQlClient : IGitHubGraphQlClient
    {
        private int _callCount;

        public bool Throws { get; init; }

        public int? FailStatusForNumber { get; init; }

        public int CallCount => _callCount;

        public Task<GitHubOpenPullRequestsResult> GetOpenPullRequestsAsync(string owner, CancellationToken cancellationToken)
        {
            // The endpoint resolves the owner before the client sees it, as the real client needs.
            ArgumentException.ThrowIfNullOrWhiteSpace(owner);
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _callCount);

            return Throws
                ? Task.FromException<GitHubOpenPullRequestsResult>(new GitHubQueryException("GitHub GraphQL query failed with HTTP 502."))
                : Task.FromResult(new GitHubOpenPullRequestsResult([TestPullRequests.Create(number: 1)], false));
        }

        public Task<GitHubPullRequestStatusDetails> GetPullRequestStatusDetailsAsync(GitHubPullRequest pullRequest, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (FailStatusForNumber == pullRequest.Number)
            {
                return Task.FromException<GitHubPullRequestStatusDetails>(
                    new GitHubQueryException("GitHub GraphQL query failed with HTTP 502."));
            }

            return Task.FromResult(new GitHubPullRequestStatusDetails(
                [],
                [],
                RequiresStatusChecks: false));
        }
    }
}
