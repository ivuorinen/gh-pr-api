using System.Collections.Concurrent;
using System.Globalization;
using GhPrApi.Caching;
using GhPrApi.GitHub;
using GhPrApi.Models;
using GhPrApi.Options;
using GhPrApi.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GhPrApi.Tests;

public sealed class PullRequestReportServiceTests
{
    [Fact]
    public async Task Second_call_inside_the_ttl_does_not_call_github_again()
    {
        var gitHub = new FakeGitHubGraphQlClient();
        var service = CreateService(gitHub);

        var first = await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        var second = await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);

        Assert.Equal(1, gitHub.ListingCallCount);
        Assert.Equal(first.TotalCount, second.TotalCount);
    }

    [Fact]
    public async Task Refresh_true_bypasses_both_tiers()
    {
        var gitHub = new FakeGitHubGraphQlClient();
        var service = CreateService(gitHub);

        await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        await service.GetOpenPullRequestsAsync(null, refresh: true, CancellationToken.None);

        Assert.Equal(2, gitHub.ListingCallCount);
    }

    [Fact]
    public async Task Concurrent_misses_hit_github_once()
    {
        var gate = new TaskCompletionSource();
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = async (_, _) =>
            {
                await gate.Task;
                return new GitHubOpenPullRequestsResult([], false);
            },
        };
        var service = CreateService(gitHub);

        var first = service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        var second = service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, gitHub.ListingCallCount);
    }

    [Fact]
    public async Task One_caller_cancelling_does_not_break_the_other()
    {
        var gate = new TaskCompletionSource();
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = async (_, _) =>
            {
                await gate.Task;
                return new GitHubOpenPullRequestsResult([], false);
            },
        };
        var service = CreateService(gitHub);
        using var cts = new CancellationTokenSource();

        var cancelled = service.GetOpenPullRequestsAsync(null, refresh: false, cts.Token);
        var survivor = service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        await cts.CancelAsync();
        gate.SetResult();

        var report = await survivor;
        Assert.Equal(0, report.TotalCount);

        try
        {
            await cancelled;
        }
        catch (OperationCanceledException)
        {
            // Awaited so a faulted or cancelled result cannot surface later as an unobserved
            // exception and make the suite flaky, and deliberately not asserted: this test is
            // about the survivor.
        }
    }

    [Fact]
    public async Task Cache_ttl_of_zero_disables_listing_caching_instead_of_throwing()
    {
        // CacheTtlSeconds is validated as >= 0 and 0 has always meant "do not cache". Handing
        // TimeSpan.Zero to HybridCache throws ArgumentOutOfRangeException, so 0 must bypass it.
        var gitHub = new FakeGitHubGraphQlClient();
        var service = CreateService(gitHub, cacheTtlSeconds: 0);

        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);
        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(2, gitHub.ListingCallCount);
    }

    [Fact]
    public async Task Owner_casing_does_not_split_the_cache_entry()
    {
        // ?owner= is accepted case-insensitively, so a raw pass-through would mint one cache
        // key per casing and double the GitHub quota usage.
        var gitHub = new FakeGitHubGraphQlClient();
        var service = CreateService(gitHub);

        await service.GetOpenPullRequestsAsync("ivuorinen", refresh: false, TestContext.Current.CancellationToken);
        await service.GetOpenPullRequestsAsync("IVUORINEN", refresh: false, TestContext.Current.CancellationToken);
        await service.GetOpenPullRequestsAsync("  IvUoRiNeN  ", refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(1, gitHub.ListingCallCount);
    }

    [Fact]
    public async Task Partial_status_failure_returns_a_degraded_report()
    {
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1), TestPullRequests.Create(number: 2)], false)),
            FailingPullRequestNumbers = [2],
        };
        var service = CreateService(gitHub);

        var report = await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);

        // DistinctBy because the "Easy wins" group is an overlay: a ready-to-merge PR is listed
        // both there and in its normal group, so flattening Groups yields it twice.
        var items = report.Groups
            .SelectMany(static g => g.PullRequests ?? [])
            .DistinctBy(static i => i.Number)
            .ToDictionary(static i => i.Number);
        Assert.True(report.Degraded);
        Assert.Equal(["ivuorinen/example#2"], report.Unresolved);
        Assert.Equal(NormalizedValues.Ci.Unknown, items[2].Ci);
        Assert.NotEqual(NormalizedValues.Ci.Unknown, items[1].Ci);
    }

    [Fact]
    public async Task Retry_after_partial_failure_only_refetches_the_missing_prs()
    {
        // This is the whole point of the split: a blip must not discard the work that
        // already succeeded.
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [
                    TestPullRequests.Create(number: 1),
                    TestPullRequests.Create(number: 2),
                    TestPullRequests.Create(number: 3),
                ], false)),
            FailingPullRequestNumbers = [3],
        };
        var service = CreateService(gitHub);

        var degraded = await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        Assert.True(degraded.Degraded);
        Assert.Equal(3, gitHub.StatusCallCount);

        gitHub.FailingPullRequestNumbers = [];
        var repaired = await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);

        Assert.False(repaired.Degraded);
        // 3 from the first attempt plus exactly 1 retry, not 3 more.
        Assert.Equal(4, gitHub.StatusCallCount);
    }

    [Fact]
    public async Task Refresh_bypasses_the_per_pr_status_cache_too()
    {
        // ?refresh=true threads DisableLocalCacheRead|DisableDistributedCacheRead into the status
        // cache as well as the listing, so even a settled six-hour entry is re-fetched. That is
        // deliberate: refresh is the documented escape hatch for a CI re-run against an unchanged
        // head commit, which the SHA-keyed cache key cannot see. Two status calls, not one.
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1)], false)),
        };
        var service = CreateService(gitHub);

        await service.GetOpenPullRequestsAsync(null, refresh: false, CancellationToken.None);
        await service.GetOpenPullRequestsAsync(null, refresh: true, CancellationToken.None);

        Assert.Equal(2, gitHub.ListingCallCount);
        Assert.Equal(2, gitHub.StatusCallCount);
    }

    [Fact]
    public async Task Status_fan_out_is_capped_and_reported_as_truncated()
    {
        // The listing is capped and says so; the work derived from it was not. At the default
        // 1000x100 limits one request could fan out to 100,000 upstream calls. Past the budget a
        // PR keeps its listing data and reads ci: unknown -- truncated, not degraded, because
        // nothing failed, the work was simply not attempted.
        const int budget = 500;
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [.. Enumerable.Range(1, budget + 5).Select(number => TestPullRequests.Create(number: number))],
                Truncated: false)),
        };
        var service = CreateService(gitHub);

        var report = await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(budget, gitHub.StatusCallCount);
        Assert.True(report.Truncated);
        Assert.False(report.Degraded);
        Assert.Null(report.Unresolved);
    }

    [Fact]
    public async Task Each_fetched_status_is_written_once_with_the_ttl_its_verdict_earns()
    {
        // The factory's own write is the only thing that gives a settled PR its six hours, and the
        // only place zero checks is kept short; deleting or inverting it used to leave every test
        // green. HybridCache must write neither tier itself: its L1 write would replace the earned
        // TTL with the pending one, and its L2 write runs in the background, racing the TTL write.
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [.. Enumerable.Range(1, 4).Select(number => TestPullRequests.Create(number: number))],
                Truncated: false)),
            StatusFactory = static pullRequest => pullRequest.Number switch
            {
                1 => OneCheck("COMPLETED", "SUCCESS"),
                2 => OneCheck("COMPLETED", "FAILURE"),
                3 => OneCheck("IN_PROGRESS", conclusion: null),
                _ => NoChecks,
            },
        };
        RecordingHybridCache? recorder = null;
        var service = CreateService(gitHub, decorateCache: inner => recorder = new RecordingHybridCache(inner));

        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        var expirations = recorder!.SetCalls
            .Where(static call => call.Key.StartsWith("status:v1:", StringComparison.Ordinal))
            .ToDictionary(
                static call => int.Parse(call.Key.Split(['#', '@'])[1], CultureInfo.InvariantCulture),
                static call => call.Options?.Expiration);
        Assert.Equal(4, expirations.Count);
        Assert.Equal(StatusCacheTtl.Settled, expirations[1]);
        Assert.Equal(TimeSpan.FromSeconds(60), expirations[2]);
        Assert.Equal(TimeSpan.FromSeconds(30), expirations[3]);
        Assert.Equal(TimeSpan.FromSeconds(30), expirations[4]);
        // Every status call is either the read, which runs no fetch, or the fetch, whose result
        // HybridCache writes to neither tier.
        Assert.All(
            recorder.GetOrCreateCalls.Where(static call => call.Key.StartsWith("status:v1:", StringComparison.Ordinal)),
            static call => Assert.True(
                call.Options!.Flags!.Value.HasFlag(HybridCacheEntryFlags.DisableUnderlyingData)
                || call.Options.Flags.Value.HasFlag(
                    HybridCacheEntryFlags.DisableLocalCacheWrite | HybridCacheEntryFlags.DisableDistributedCacheWrite)));

        // A hit inside the window neither calls GitHub nor writes the entry again.
        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(4, gitHub.StatusCallCount);
        Assert.Equal(4, recorder.SetCalls.Count(static call => call.Key.StartsWith("status:v1:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_fetch_shared_with_a_caller_that_cancelled_still_writes_its_ttl()
    {
        // HybridCache runs one fetch per key for every caller waiting on it, and the fetch outlives
        // the caller that started it. That caller cancelling must not cost the others the durable
        // write: once L1 expired, reads would fall back to whatever L2 held before, a passing entry
        // the current checks no longer support included.
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1)],
                Truncated: false)),
            StatusFactory = static _ => OneCheck("COMPLETED", "SUCCESS"),
            StatusGate = _ =>
            {
                fetchStarted.TrySetResult();
                return release.Task;
            },
        };
        RecordingHybridCache? recorder = null;
        var service = CreateService(gitHub, decorateCache: inner => recorder = new RecordingHybridCache(inner));
        using var cts = new CancellationTokenSource();

        var starter = service.GetOpenPullRequestsAsync(null, refresh: false, cts.Token);
        await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var joiner = service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);
        Assert.True(
            SpinWait.SpinUntil(
                () => recorder!.GetOrCreateCalls.Count(static call =>
                    call.Key.StartsWith("status:v1:", StringComparison.Ordinal)
                    && !call.Options!.Flags!.Value.HasFlag(HybridCacheEntryFlags.DisableUnderlyingData)) == 2,
                TimeSpan.FromSeconds(10)),
            "The second caller never joined the status fetch in flight.");

        await cts.CancelAsync();
        release.SetResult();
        await joiner;

        try
        {
            await starter;
        }
        catch (OperationCanceledException)
        {
            // Awaited so the cancelled caller's outcome cannot surface later as an unobserved
            // exception, and deliberately not asserted: this test is about the write.
        }

        Assert.Equal(1, gitHub.StatusCallCount);
        var write = Assert.Single(recorder!.SetCalls, static call => call.Key.StartsWith("status:v1:", StringComparison.Ordinal));
        Assert.Equal(StatusCacheTtl.Settled, write.Options?.Expiration);
    }

    [Fact]
    public async Task A_pr_with_more_checks_than_were_read_marks_the_report_truncated()
    {
        // The listing limits already set `truncated`; the per-PR context limit is the same kind
        // of cut and must reach the caller the same way.
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1), TestPullRequests.Create(number: 2)], Truncated: false)),
            StatusFactory = static pullRequest => pullRequest.Number == 2
                ? OneCheck("COMPLETED", "SUCCESS") with { ChecksTruncated = true }
                : OneCheck("COMPLETED", "SUCCESS"),
        };
        var service = CreateService(gitHub);

        var report = await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.True(report.Truncated);
        Assert.False(report.Degraded);
        Assert.Equal(NormalizedValues.Ci.Passing, ItemNumbered(report, 1).Ci);
        Assert.Equal(NormalizedValues.Ci.Pending, ItemNumbered(report, 2).Ci);
    }

    [Fact]
    public async Task A_pr_polled_before_its_checks_register_is_refetched_once_they_do()
    {
        // Zero checks with no branch protection reads as passing. Cached for the settled six
        // hours, a PR polled in the seconds before its first check registered stayed "passing"
        // -- an Easy win -- while that check went on to fail. One-second pending TTL, so the
        // test waits for real expiry instead of reaching into HybridCache's clock.
        var statusCalls = 0;
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1)], Truncated: false)),
            StatusFactory = _ => Interlocked.Increment(ref statusCalls) == 1
                ? NoChecks
                : OneCheck("COMPLETED", "FAILURE"),
        };
        var service = CreateService(gitHub, statusCacheTtlSeconds: 1);

        var before = await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current.CancellationToken);
        var after = await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(NormalizedValues.Ci.Passing, ItemNumbered(before, 1).Ci);
        Assert.Equal(NormalizedValues.Ci.Failing, ItemNumbered(after, 1).Ci);
        Assert.Equal(2, gitHub.StatusCallCount);
    }

    [Fact]
    public async Task A_settled_status_outlives_the_pending_ttl_without_a_durable_tier()
    {
        // Program.cs falls back to MemoryDistributedCache when the SQLite file cannot be opened,
        // and HybridCache ignores that backend, so L1 is the only tier. A settled verdict written
        // to L2 alone was then kept for the pending TTL only, and every unchanged settled PR was
        // fetched from GitHub again once that ran out. One-second pending TTL, as above.
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1)], Truncated: false)),
            StatusFactory = static _ => OneCheck("COMPLETED", "SUCCESS"),
        };
        var service = CreateService(gitHub, statusCacheTtlSeconds: 1, memoryFallback: true);

        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current.CancellationToken);
        await service.GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

        Assert.Equal(1, gitHub.StatusCallCount);
    }

    [Fact]
    public async Task A_cached_listing_survives_a_process_restart()
    {
        // L2 is the only reason the SQLite tier exists, and its serializer constrains the shape
        // of every cached model (see the comment in GitHubModels.cs). A second provider over the
        // same file is what a redeploy looks like: L1 empty, L2 warm. Without this the
        // deserialize direction was never executed by any test.
        var path = Path.Combine(Path.GetTempPath(), $"ghpr-l2-{Guid.NewGuid():N}.db");
        var gitHub = new FakeGitHubGraphQlClient
        {
            ListingFactory = (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult(
                [TestPullRequests.Create(number: 1) with { Labels = ["dependencies"] }], Truncated: false)),
        };

        try
        {
            await CreateService(gitHub, cachePath: path)
                .GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

            // HybridCache writes L2 on a background task, so the restart has to be sequenced
            // after the listing entry actually lands, not merely after the call returns.
            await WaitForDurableWriteAsync(path, "listing:v1:ivuorinen", TestContext.Current.CancellationToken);

            var afterRestart = await CreateService(gitHub, cachePath: path)
                .GetOpenPullRequestsAsync(null, refresh: false, TestContext.Current.CancellationToken);

            Assert.Equal(1, gitHub.ListingCallCount);
            Assert.Equal(1, afterRestart.TotalCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    /// <summary>Blocks until the durable cache holds a row for the given key fragment.</summary>
    /// <remarks>
    /// Waiting for *any* row is not enough: one report writes a listing entry and a status entry,
    /// and whichever lands first would satisfy a bare count while the one under test is still in
    /// flight. On timeout the keys that did arrive are reported, so a change to how HybridCache
    /// names L2 entries fails with the reason rather than as a mystery.
    /// </remarks>
    private static async Task WaitForDurableWriteAsync(string path, string keyFragment, CancellationToken cancellationToken)
    {
        var seen = new List<string>();

        for (var attempt = 0; attempt < 200; attempt++)
        {
            seen.Clear();

            await using (var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
            {
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT key FROM cache;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);

                while (await reader.ReadAsync(cancellationToken))
                {
                    seen.Add(reader.GetString(0));
                }
            }

            if (seen.Any(key => key.Contains(keyFragment, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(25, cancellationToken);
        }

        Assert.Fail($"No durable cache key containing '{keyFragment}' appeared. Keys seen: [{string.Join(", ", seen)}]");
    }

    private static readonly GitHubPullRequestStatusDetails NoChecks = new([], [], RequiresStatusChecks: false);

    private static GitHubPullRequestStatusDetails OneCheck(string status, string? conclusion) => new(
        [new GitHubStatusCheck("CheckRun", "build", status, conclusion, State: null, IsRequired: true)],
        [],
        RequiresStatusChecks: false);

    private static PullRequestItem ItemNumbered(PullRequestReport report, int number) => report.Groups
        .SelectMany(static g => g.PullRequests ?? [])
        .First(item => item.Number == number);

    private static PullRequestReportService CreateService(
        FakeGitHubGraphQlClient gitHub,
        int cacheTtlSeconds = 300,
        string? cachePath = null,
        int statusCacheTtlSeconds = 30,
        Func<HybridCache, HybridCache>? decorateCache = null,
        bool memoryFallback = false)
    {
        var services = new ServiceCollection();

        if (cachePath is not null)
        {
            services.AddSingleton<IDistributedCache>(
                new SqliteDistributedCache(cachePath, TimeProvider.System));
        }

        // The durable tier Program.cs registers when the SQLite file cannot be opened.
        if (memoryFallback)
        {
            services.AddSingleton<IDistributedCache>(new MemoryDistributedCache(
                Microsoft.Extensions.Options.Options.Create(new MemoryDistributedCacheOptions())));
        }

        services.AddHybridCache();
        var provider = services.BuildServiceProvider();

        var options = new FakeOptionsMonitor<GitHubOptions>(new GitHubOptions
        {
            Owner = "ivuorinen",
            CacheTtlSeconds = cacheTtlSeconds,
            StatusCacheTtlSeconds = statusCacheTtlSeconds,
        });

        var cache = provider.GetRequiredService<HybridCache>();

        return new PullRequestReportService(
            gitHub,
            TestSupport.CreateBuilder(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero)),
            decorateCache is null ? cache : decorateCache(cache),
            new CiNormalizer(),
            options,
            NullLogger<PullRequestReportService>.Instance);
    }

    private sealed class FakeGitHubGraphQlClient : IGitHubGraphQlClient
    {
        private int _listingCallCount;
        private int _statusCallCount;

        public Func<string, CancellationToken, Task<GitHubOpenPullRequestsResult>> ListingFactory { get; init; } =
            static (_, _) => Task.FromResult(new GitHubOpenPullRequestsResult([], false));

        public IReadOnlyCollection<int> FailingPullRequestNumbers { get; set; } = [];

        /// <summary>
        /// The status each PR reports. The default, no checks and no branch protection, is what
        /// the fake returned for every PR before this was configurable; it normalizes to passing.
        /// </summary>
        public Func<GitHubPullRequest, GitHubPullRequestStatusDetails> StatusFactory { get; set; } =
            static _ => NoChecks;

        /// <summary>
        /// Awaited inside every status fetch before it returns. A test holds a fetch in flight with
        /// it to line up the callers that share one fetch; the default lets each fetch finish at once.
        /// It receives the fetch's token, HybridCache's shared one, not any single caller's.
        /// </summary>
        public Func<CancellationToken, Task> StatusGate { get; init; } = static _ => Task.CompletedTask;

        public int ListingCallCount => _listingCallCount;

        public int StatusCallCount => _statusCallCount;

        public Task<GitHubOpenPullRequestsResult> GetOpenPullRequestsAsync(string owner, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _listingCallCount);
            return ListingFactory(owner, cancellationToken);
        }

        public async Task<GitHubPullRequestStatusDetails> GetPullRequestStatusDetailsAsync(
            GitHubPullRequest pullRequest,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _statusCallCount);
            await StatusGate(cancellationToken);

            if (FailingPullRequestNumbers.Contains(pullRequest.Number))
            {
                throw new GitHubQueryException("GitHub GraphQL query failed with HTTP 502.");
            }

            return StatusFactory(pullRequest);
        }
    }

    /// <summary>
    /// Delegates to a real <see cref="HybridCache"/> and records the entry options of every call.
    /// </summary>
    /// <remarks>
    /// The TTL the service picks is only observable as the options it passes. Reading it back
    /// from the durable tier would race HybridCache's background writes, so the decision is
    /// asserted where it is made. A GetOrCreateAsync call is recorded once the inner call has
    /// returned, by which point a caller of a key already in flight has joined that fetch.
    /// </remarks>
    private sealed class RecordingHybridCache(HybridCache inner) : HybridCache
    {
        public ConcurrentQueue<(string Key, HybridCacheEntryOptions? Options)> GetOrCreateCalls { get; } = new();

        public ConcurrentQueue<(string Key, HybridCacheEntryOptions? Options)> SetCalls { get; } = new();

        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            var pending = inner.GetOrCreateAsync(key, state, factory, options, tags, cancellationToken);
            GetOrCreateCalls.Enqueue((key, options));
            return pending;
        }

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            SetCalls.Enqueue((key, options));
            return inner.SetAsync(key, value, options, tags, cancellationToken);
        }

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(key, cancellationToken);

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            inner.RemoveByTagAsync(tag, cancellationToken);
    }
}
