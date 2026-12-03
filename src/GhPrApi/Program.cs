using System.Globalization;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using GhPrApi.Caching;
using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.OpenApi;
using GhPrApi.Options;
using GhPrApi.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

// Environment variables pick up stray whitespace easily -- a trailing newline from a secrets
// file or a copy-paste is the common case. Trim once here, before validation, so the endpoint's
// owner check and the cache key cannot disagree about what the configured owner is, and so a
// token with a trailing newline does not fail auth with a confusing upstream error.
builder.Services.PostConfigure<GitHubOptions>(options =>
{
    options.Owner = options.Owner?.Trim() ?? string.Empty;
    options.Token = options.Token?.Trim();
    options.CachePath = options.CachePath?.Trim() ?? string.Empty;
});

builder.Services
    .AddOptions<GitHubOptions>()
    .Bind(builder.Configuration.GetSection(GitHubOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Owner), "GitHub:Owner is required.")
    .Validate(options => options.CacheTtlSeconds is >= 0 and <= 86_400, "GitHub:CacheTtlSeconds must be between 0 and 86400.")
    .Validate(options => options.RepositoryLimit is >= 1 and <= 1_000, "GitHub:RepositoryLimit must be between 1 and 1000.")
    .Validate(options => options.PullRequestLimitPerRepository is >= 1 and <= 100, "GitHub:PullRequestLimitPerRepository must be between 1 and 100.")
    .Validate(options => options.StatusCheckLimitPerPullRequest is >= 1 and <= 100, "GitHub:StatusCheckLimitPerPullRequest must be between 1 and 100.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.CachePath), "GitHub:CachePath is required.")
    .Validate(options => options.StatusCacheTtlSeconds is >= 5 and <= 3600, "GitHub:StatusCacheTtlSeconds must be between 5 and 3600.")
    .ValidateOnStart();

builder.Services.AddProblemDetails();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ReviewNormalizer>();
builder.Services.AddSingleton<CiNormalizer>();
builder.Services.AddSingleton<BranchNormalizer>();
builder.Services.AddSingleton<RobotDetector>();
builder.Services.AddSingleton<DependencyNameDetector>();
builder.Services.AddSingleton<SecurityDetector>();
builder.Services.AddSingleton<PullRequestReportBuilder>();
builder.Services.AddSingleton<MarkdownReportFormatter>();
builder.Services.AddSingleton<HtmlReportFormatter>();
builder.Services.AddSingleton<IDistributedCache>(serviceProvider =>
{
    var gitHubOptions = serviceProvider.GetRequiredService<IOptionsMonitor<GitHubOptions>>().CurrentValue;
    var logger = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("GhPrApi.Caching");
    var timeProvider = serviceProvider.GetRequiredService<TimeProvider>();

    try
    {
        return new SqliteDistributedCache(
            gitHubOptions.CachePath,
            timeProvider,
            serviceProvider.GetRequiredService<ILogger<SqliteDistributedCache>>());
    }
    catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
    {
        // Fail open. The durable tier is an optimisation, never a source of truth, so an
        // unmounted or unwritable volume must cost a cold start rather than availability.
        logger.LogWarning(
            ex,
            "Durable cache unavailable at {CachePath}; running with the in-memory tier only.",
            gitHubOptions.CachePath);
        return new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
    }
});

builder.Services.AddHybridCache();
builder.Services.AddSingleton<GitHubApiHealthState>();
builder.Services.AddScoped<PullRequestReportService>();

builder.Services.AddHttpClient<IGitHubGraphQlClient, GitHubGraphQlClient>(client =>
{
    client.BaseAddress = new Uri("https://api.github.com/graphql");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("gh-pr-api/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
})
.AddStandardResilienceHandler(options =>
{
    // Default AttemptTimeout (10s) is too tight for GitHub GraphQL under load -- raised so a
    // slow-but-real response isn't cut off and retried needlessly. CircuitBreaker.SamplingDuration
    // must be >= 2x AttemptTimeout; TotalRequestTimeout comfortably covers the retry budget
    // (up to 4 attempts at 15s each) so a sustained outage still fails within a bounded time.
    options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
    options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
    options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(70);
});

builder.Services.AddOpenApi();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // The limiter is shared by all callers, so a client retrying blind spends everyone else's
    // permits. FixedWindowRateLimiter already knows when the window reopens; pass it on so one
    // wait replaces a retry storm.
    options.OnRejected = async (context, _) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        // The limiter writes no body, and the OpenAPI document declares Problem Details for the
        // 429. Results.Problem writes it as JSON even when the ProblemDetails writer declines a
        // text-only Accept, the same as the 400 and 503 responses; status-code pages fell back
        // to text/plain there.
        await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests)
            .ExecuteAsync(context.HttpContext)
            .ConfigureAwait(false);
    };

    // Two budgets, not one. A cached read is cheap; ?refresh=true bypasses every tier and costs
    // one listing request per 10 repositories plus one per open pull request. Sharing a 10/min
    // budget let an unauthenticated caller spend roughly ten times GitHub's hourly GraphQL
    // allowance -- the operator's token, not this process, is the resource under protection.
    options.AddPolicy(RateLimiterPolicies.GitHubApi, httpContext =>
    {
        // bool.TryParse, not a string compare: it is exactly what the endpoint's `bool? refresh`
        // parameter binds with, so no spelling that reaches the expensive path can miss here.
        var refresh = bool.TryParse(httpContext.Request.Query["refresh"], out var requested) && requested;

        return RateLimitPartition.GetFixedWindowLimiter(
            refresh ? "refresh" : "cached",
            _ => new FixedWindowRateLimiterOptions
            {
                // One refresh per minute still comfortably beats the 300s listing TTL.
                PermitLimit = refresh ? 1 : 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
    });
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseRateLimiter();

app.MapOpenApi("/openapi/v1.json");

app.MapGet("/health/live", () => Results.Ok(new HealthResponse("ok")))
    .WithName("Liveness")
    .WithSummary("Returns process liveness.");

app.MapGet("/health/ready", GetReadiness)
    .WithName("Readiness")
    .WithSummary("Returns readiness based on required configuration. Reports last known GitHub reachability without gating on it.");

app.MapGet("/api/github/open-pull-requests", GetOpenPullRequestsAsync)
    .WithName("GetOpenPullRequests")
    .WithSummary("Lists currently open pull requests across public, non-archived GitHub repositories owned by the configured account. Format via ?format=json|markdown|md|html, defaults to json.")
    // One Produces per status code, the most Microsoft.AspNetCore.OpenApi 10.x documents on every
    // runtime; TextResponseBodies adds the Markdown and HTML bodies.
    .Produces<PullRequestReport>()
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status429TooManyRequests)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .AddOpenApiOperationTransformer(
        TextResponseBodies.For(StatusCodes.Status200OK, StatusCodes.Status503ServiceUnavailable))
    .RequireRateLimiting(RateLimiterPolicies.GitHubApi);

app.MapGet("/api/github/open-pull-requests.json", GetOpenPullRequestsJsonAsync)
    .WithName("GetOpenPullRequestsJson")
    .WithSummary("Same as GET /api/github/open-pull-requests, always as JSON regardless of ?format=.")
    .Produces<PullRequestReport>()
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status429TooManyRequests)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .RequireRateLimiting(RateLimiterPolicies.GitHubApi);

app.MapGet("/api/github/open-pull-requests.html", GetOpenPullRequestsHtmlAsync)
    .WithName("GetOpenPullRequestsHtml")
    .WithSummary("Same as GET /api/github/open-pull-requests, rendered as an HTML page, regardless of ?format=.")
    .Produces<string>(StatusCodes.Status200OK, "text/html")
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status429TooManyRequests)
    .Produces<string>(StatusCodes.Status503ServiceUnavailable, "text/html")
    .RequireRateLimiting(RateLimiterPolicies.GitHubApi);

app.Run();

static IResult GetReadiness(IOptionsMonitor<GitHubOptions> options, GitHubApiHealthState healthState)
{
    if (string.IsNullOrWhiteSpace(options.CurrentValue.Token))
    {
        return Results.Problem(
            title: "GitHub token is not configured.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    // GitHub reachability is reported, never gated on. Gating deadlocks: only a served
    // request can clear the flag, and an orchestrator honouring a 503 stops sending them,
    // so one transient upstream blip took this instance out of rotation permanently.
    // An outage already surfaces to callers as 503 "Unable to query GitHub." -- the right layer.
    return Results.Ok(new HealthResponse("ready", healthState.IsHealthy));
}

static async Task<IResult> GetOpenPullRequestsAsync(
    string? owner,
    bool? refresh,
    string? format,
    PullRequestReportService reports,
    MarkdownReportFormatter markdown,
    HtmlReportFormatter html,
    IOptionsMonitor<GitHubOptions> gitHubOptions,
    ILogger<Program> logger,
    CancellationToken cancellationToken)
{
    var responseFormat = ParseFormat(format);
    if (responseFormat is null)
    {
        return Results.Problem(
            title: "Unsupported format.",
            detail: "Use format=json, format=markdown, format=md, or format=html.",
            statusCode: StatusCodes.Status400BadRequest);
    }

    return await RenderReportAsync(responseFormat.Value, owner, refresh == true, reports, markdown, html, gitHubOptions, logger, cancellationToken).ConfigureAwait(false);
}

static Task<IResult> GetOpenPullRequestsJsonAsync(
    string? owner,
    bool? refresh,
    PullRequestReportService reports,
    MarkdownReportFormatter markdown,
    HtmlReportFormatter html,
    IOptionsMonitor<GitHubOptions> gitHubOptions,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
    RenderReportAsync(ResponseFormat.Json, owner, refresh == true, reports, markdown, html, gitHubOptions, logger, cancellationToken);

static Task<IResult> GetOpenPullRequestsHtmlAsync(
    string? owner,
    bool? refresh,
    PullRequestReportService reports,
    MarkdownReportFormatter markdown,
    HtmlReportFormatter html,
    IOptionsMonitor<GitHubOptions> gitHubOptions,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
    RenderReportAsync(ResponseFormat.Html, owner, refresh == true, reports, markdown, html, gitHubOptions, logger, cancellationToken);

static ResponseFormat? ParseFormat(string? format)
{
    if (string.IsNullOrWhiteSpace(format))
    {
        return ResponseFormat.Json;
    }

    return format.Trim().ToUpperInvariant() switch
    {
        "JSON" => ResponseFormat.Json,
        "MARKDOWN" or "MD" => ResponseFormat.Markdown,
        "HTML" => ResponseFormat.Html,
        _ => null,
    };
}

static async Task<IResult> RenderReportAsync(
    ResponseFormat format,
    string? owner,
    bool refresh,
    PullRequestReportService reports,
    MarkdownReportFormatter markdown,
    HtmlReportFormatter html,
    IOptionsMonitor<GitHubOptions> gitHubOptions,
    ILogger<Program> logger,
    CancellationToken cancellationToken)
{
    // The upstream token belongs to the operator, and this endpoint is unauthenticated.
    // An unconstrained ?owner= let any caller point that token at an arbitrary account and,
    // with ?refresh=true, force a full uncached scan of it -- draining the token's quota.
    // Restricting the override to the configured owner also makes the report coalescer
    // effective again: one owner means one cache key means one in-flight fetch.
    var configuredOwner = gitHubOptions.CurrentValue.Owner;
    if (!string.IsNullOrWhiteSpace(owner)
        && !owner.Trim().Equals(configuredOwner, StringComparison.OrdinalIgnoreCase))
    {
        return Results.Problem(
            title: "Unsupported owner.",
            detail: $"This instance only serves '{configuredOwner}'. Omit ?owner= or set it to that value.",
            statusCode: StatusCodes.Status400BadRequest);
    }

    try
    {
        var report = await reports.GetOpenPullRequestsAsync(owner, refresh, cancellationToken).ConfigureAwait(false);

        return format switch
        {
            ResponseFormat.Markdown => Results.Text(markdown.Format(report), "text/markdown; charset=utf-8"),
            ResponseFormat.Html => Results.Text(html.Format(report), "text/html; charset=utf-8"),
            _ => Results.Ok(report),
        };
    }
    catch (GitHubQueryException ex)
    {
        // Bound and logged: the response carries a fixed public string, so this is the only
        // place the real cause reaches an operator. It matters most when GitHub was never
        // called at all -- an unconfigured token throws here and would otherwise be reported,
        // silently, as "unable to query GitHub".
        logger.LogWarning(ex, "Report request failed: {Reason}", ex.Message);

        return format switch
        {
            ResponseFormat.Markdown => Results.Text("Unable to query GitHub.", "text/markdown; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable),
            ResponseFormat.Html => Results.Text(HtmlReportFormatter.FormatError("Unable to query GitHub."), "text/html; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Problem(title: "Unable to query GitHub.", statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }
}

internal enum ResponseFormat
{
    Json,
    Markdown,
    Html,
}

internal static class RateLimiterPolicies
{
    public const string GitHubApi = "github-api";
}

public sealed record HealthResponse(string Status, bool? GitHubReachable = null);
