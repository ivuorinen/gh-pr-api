using GhPrApi.Models;
using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class ReviewNormalizerTests
{
    private readonly ReviewNormalizer _normalizer = new();

    // TheoryData, not InlineData: the expected values are properties, not compile-time constants.
    public static TheoryData<string?, string> ReviewDecisions { get; } = new()
    {
        { "APPROVED", NormalizedValues.Review.Approved },
        { "CHANGES_REQUESTED", NormalizedValues.Review.ChangesRequested },
        { "REVIEW_REQUIRED", NormalizedValues.Review.AwaitingReview },
        { null, NormalizedValues.Review.AwaitingReview },
    };

    [Theory]
    [MemberData(nameof(ReviewDecisions))]
    public void Normalize_maps_review_decision(string? input, string expected)
    {
        Assert.Equal(expected, _normalizer.Normalize(input));
    }
}
