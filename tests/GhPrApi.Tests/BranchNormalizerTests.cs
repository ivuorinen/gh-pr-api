using GhPrApi.Models;
using GhPrApi.Services;
using Xunit;

namespace GhPrApi.Tests;

public sealed class BranchNormalizerTests
{
    private readonly BranchNormalizer _normalizer = new();

    // TheoryData, not InlineData: the expected values are properties, not compile-time constants.
    public static TheoryData<string?, string?, string> BranchStatuses { get; } = new()
    {
        { "CONFLICTING", "DIRTY", NormalizedValues.Branch.Conflict },
        { "MERGEABLE", "BEHIND", NormalizedValues.Branch.Behind },
        { "MERGEABLE", "CLEAN", NormalizedValues.Branch.UpToDate },
        { "UNKNOWN", "UNKNOWN", NormalizedValues.Branch.Unknown },
        { null, null, NormalizedValues.Branch.Unknown },
    };

    [Theory]
    [MemberData(nameof(BranchStatuses))]
    public void Normalize_maps_branch_status(string? mergeable, string? mergeStateStatus, string expected)
    {
        Assert.Equal(expected, _normalizer.Normalize(mergeable, mergeStateStatus));
    }
}
