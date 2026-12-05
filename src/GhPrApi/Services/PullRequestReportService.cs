using System.Collections.Concurrent;
using GhPrApi.Caching;
using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.Options;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace GhPrApi.Services;

public sealed class PullRequestReportService
{
    private const int MaxConcurrentStatusRequests = 8;

    // The listing is capped and reports it via `truncated`; the work derived from it was not.
    // MaxConcurrentStatusRequests throttles concurrency, not total, so at the default
    // RepositoryLimit x PullRequestLimitPerRepository of 1000 x 100 a single inbound request
    // could fan out to 100,000 upstream calls -- more than the token's hourly GraphQL budget,
    // and hours of wall clock with no request timeout to cut it short.
    // ponytail: a flat cap, well above any realistic open-PR count. Promote it to a
    // GitHub:StatusRequestBudget option only if a deployment actually needs a different one.
    private const int MaxStatusRequestsPerReport = 500;

    private readonly IGitHubGraphQlClient _gitHub;
    private readonly PullRequestReportBuilder _builder;
    private readonly HybridCache _cache;
    private readonly CiNormalizer _ciNormalizer;
    private readonly IOptionsMonitor<GitHubOptions> _options;
    private readonly ILogger<PullRequestReportService> _logger;

    public PullRequestReportService(
        IGitHubGraphQlClient gitHub,
        PullRequestReportBuilder builder,
        HybridCache cache,
        CiNormalizer ciNormalizer,
        IOptionsMonitor<GitHubOptions> options,
        ILogger<PullRequestReportService> logger)
    {
        _gitHub = gitHub;
        _builder = builder;
        _cache = cache;
        _ciNormalizer = ciNormalizer;
        _options = options;
        _logger = logger;
    }

    public async Task<PullRequestReport> GetOpenPullRequestsAsync(
        string? ownerOverride,
        bool refresh,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var owner = ResolveOwner(ownerOverride, options.Owner);
        var flags = refresh
            ? HybridCacheEntryFlags.DisableLocalCacheRead | HybridCacheEntryFlags.DisableDistributedCacheRead
            : HybridCacheEntryFlags.None;

        // CacheTtlSeconds is validated as >= 0, and 0 has always meant "do not cache the
        // listing". HybridCache rejects a non-positive Expiration outright
        // (ArgumentOutOfRangeException: "The relative expiration value must be positive"), so
        // that case has to bypass the cache rather than be handed to it.
        var listing = options.CacheTtlSeconds <= 0
            ? await _gitHub.GetOpenPullRequestsAsync(owner, cancellationToken).ConfigureAwait(false)
            : await _cache.GetOrCreateAsync(
                $"listing:v1:{owner}",
                (Client: _gitHub, Owner: owner),
                static (state, token) => new ValueTask<GitHubOpenPullRequestsResult>(
                    state.Client.GetOpenPullRequestsAsync(state.Owner, token)),
                new HybridCacheEntryOptions
                {
                    Expiration = TimeSpan.FromSeconds(options.CacheTtlSeconds),
                    Flags = flags,
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

        var (enriched, unresolvedIds) = await AddStatusDetailsAsync(listing.PullRequests, flags, cancellationToken)
            .ConfigureAwait(false);

        // The assembled report is deliberately not cached: it is derived from the parts above,
        // and caching it would restore the all-or-nothing unit this split exists to remove.
        // Past MaxStatusRequestsPerReport, statuses were not fetched at all.
        var truncated = listing.Truncated
            || listing.PullRequests.Count > MaxStatusRequestsPerReport
            || enriched.Any(static pullRequest => pullRequest.StatusDetails?.ChecksTruncated == true);

        return _builder.Build(owner, enriched, truncated, unresolvedIds);
    }

    /// <summary>
    /// Each pull request with its status details, in listing order, and the sorted ids of the
    /// ones whose status could not be fetched (null when there are none).
    /// </summary>
    private async Task<(GitHubPullRequest[] Enriched, string[]? UnresolvedIds)> AddStatusDetailsAsync(
        IReadOnlyList<GitHubPullRequest> pullRequests,
        HybridCacheEntryFlags flags,
        CancellationToken cancellationToken)
    {
        var enriched = new GitHubPullRequest[pullRequests.Count];
        var unresolved = new ConcurrentBag<string>();
        var statusBudget = Math.Min(pullRequests.Count, MaxStatusRequestsPerReport);

        // Past the budget the pull request keeps its listing data and reports ci: unknown. That
        // is `truncated`, not `degraded`: nothing failed, the work was simply not attempted, and
        // the two flags mean different things to a caller.
        for (var index = statusBudget; index < pullRequests.Count; index++)
        {
            enriched[index] = pullRequests[index] with { StatusUnresolved = true };
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, statusBudget),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxConcurrentStatusRequests,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var pullRequest = pullRequests[index];
                try
                {
                    var details = await GetStatusDetailsAsync(pullRequest, flags, token).ConfigureAwait(false);
                    enriched[index] = pullRequest with { StatusDetails = details };
                }
                catch (GitHubQueryException ex)
                {
                    // One pull request's status failing must not discard the whole fetch.
                    // Nothing is cached for this key, so a retry re-fetches only this one.
                    var id = $"{pullRequest.RepositoryNameWithOwner}#{pullRequest.Number}";
                    _logger.LogWarning(ex, "Status details unresolved for {PullRequest}.", id);
                    enriched[index] = pullRequest with { StatusUnresolved = true };
                    unresolved.Add(id);
                }
            }).ConfigureAwait(false);

        var unresolvedIds = unresolved.IsEmpty
            ? null
            : unresolved.Order(StringComparer.Ordinal).ToArray();

        return (enriched, unresolvedIds);
    }

    private static string ResolveOwner(string? ownerOverride, string configuredOwner)
    {
        if (string.IsNullOrWhiteSpace(ownerOverride))
        {
            return configuredOwner;
        }

        var owner = ownerOverride.Trim();

        // The endpoint accepts ?owner= case-insensitively, and the owner is part of the cache
        // key. Folding to the configured casing keeps ?owner=IVUORINEN and ?owner=ivuorinen on
        // one entry; passing the raw value through would mint two and double the GitHub quota
        // usage this split exists to reduce.
        return owner.Equals(configuredOwner, StringComparison.OrdinalIgnoreCase)
            ? configuredOwner
            : owner;
    }

    private async Task<GitHubPullRequestStatusDetails> GetStatusDetailsAsync(
        GitHubPullRequest pullRequest,
        HybridCacheEntryFlags flags,
        CancellationToken cancellationToken)
    {
        var pendingTtl = TimeSpan.FromSeconds(_options.CurrentValue.StatusCacheTtlSeconds);

        // v2 since ChecksTruncated joined the cached details. A v1 entry read back has it false,
        // so a green first page cached for six hours would keep reading passing past the
        // truncation rule; a new key makes the durable tier miss them once instead.
        var key = $"status:v2:{pullRequest.RepositoryNameWithOwner}#{pullRequest.Number}@{pullRequest.HeadRefOid}";

        // A read first: L1, then L2, which refills L1 for at most the pending TTL. It never runs
        // a fetch (DisableUnderlyingData), caches nothing on a miss and returns null. Refresh
        // flags skip both reads, so ?refresh=true always misses here.
        var cached = await _cache.GetOrCreateAsync<GitHubPullRequestStatusDetails?>(
            key,
            static _ => ValueTask.FromResult<GitHubPullRequestStatusDetails?>(null),
            new HybridCacheEntryOptions
            {
                Expiration = pendingTtl,
                Flags = flags | HybridCacheEntryFlags.DisableUnderlyingData,
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached;
        }

        // On a miss, one fetch shared by every caller of the key. HybridCache fixes entry options
        // before the factory runs, so the TTL cannot depend on what was fetched: GetOrCreateAsync
        // writes neither tier, and the factory writes both once the verdict is known, with the
        // TTL it earns. Each tier HybridCache wrote itself went wrong: its L1 write replaced the
        // settled entry with the pending TTL, which left L1 alone holding it for that long when
        // the durable tier is the MemoryDistributedCache fallback HybridCache ignores, and its L2
        // write ran in the background after releasing the callers, racing this one. The write sits
        // inside the factory because the fetch outlives the caller that started it: written after
        // GetOrCreateAsync, it was lost whenever that caller cancelled.
        return await _cache.GetOrCreateAsync(
            key,
            (Service: this, PullRequest: pullRequest, Key: key, PendingTtl: pendingTtl),
            static async (state, token) =>
            {
                var details = await state.Service._gitHub
                    .GetPullRequestStatusDetailsAsync(state.PullRequest, token)
                    .ConfigureAwait(false);

                await state.Service._cache.SetAsync(
                    state.Key,
                    details,
                    new HybridCacheEntryOptions { Expiration = state.Service.TtlFor(details, state.PendingTtl) },
                    cancellationToken: token).ConfigureAwait(false);

                return details;
            },
            new HybridCacheEntryOptions
            {
                Expiration = pendingTtl,
                Flags = flags
                    | HybridCacheEntryFlags.DisableLocalCacheWrite
                    | HybridCacheEntryFlags.DisableDistributedCacheWrite,
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The cache lifetime a status result earns, from the CI verdict it produces.
    /// </summary>
    /// <remarks>
    /// Zero checks is never settled. CI normalizes it to passing when nothing is required, and a
    /// PR polled in the seconds between opening and its first check registering would then be held
    /// as passing -- and shown as an Easy win -- for six hours while its CI ran. It keeps the
    /// pending TTL, so the next fetch sees the checks once they exist.
    /// </remarks>
    private TimeSpan TtlFor(GitHubPullRequestStatusDetails details, TimeSpan pendingTtl)
    {
        if (details.StatusChecks.Count == 0)
        {
            return pendingTtl;
        }

        return StatusCacheTtl.For(_ciNormalizer.Normalize(details), pendingTtl);
    }
}
