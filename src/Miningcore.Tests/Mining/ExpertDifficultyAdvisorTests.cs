using System;
using Miningcore.Configuration;
using Miningcore.Mining;
using Xunit;

namespace Miningcore.Tests.Mining;

public class ExpertDifficultyAdvisorTests
{
    private static readonly PoolMiningProfileConfig profile = new()
    {
        DifficultyFactor = 2428,
        HashrateUnitScale = 1_000_000_000_000,
        ExpectedSharesPerSecond = 0.0959,
        ExpertMinimumSharesPerSecond = 0.09,
        ExpertMaximumSharesPerSecond = 0.12,
        ExpertMinimumObservationSeconds = 1800,
        ExpertMinimumAcceptedShares = 180,
    };

    [Fact]
    public void Evaluate_DoesNotWarnDuringShortStartPhase()
    {
        var result = ExpertDifficultyAdvisor.Evaluate(MiningDifficultyMode.Fixed, 1799, 179,
            0.041, 0.041, 2428, profile);

        Assert.False(result.ShouldWarn);
    }

    [Fact]
    public void Evaluate_DoesNotWarnOrChangeSmartStart()
    {
        var result = ExpertDifficultyAdvisor.Evaluate(MiningDifficultyMode.SmartStart, 3600, 1000,
            1.84, 1.84, 2428, profile);

        Assert.False(result.ShouldWarn);
        Assert.Null(result.RecommendedDifficulty);
        Assert.Equal(2428, result.CurrentDifficulty);
    }

    [Theory]
    [InlineData(0.041, "low")]
    [InlineData(1.84, "high")]
    public void Evaluate_WarnsForStatisticallyEstablishedFixedMismatch(double sharesPerSecond, string expectedKind)
    {
        var result = ExpertDifficultyAdvisor.Evaluate(MiningDifficultyMode.Fixed, 1800, 180,
            sharesPerSecond, sharesPerSecond, 2428, profile);

        Assert.True(result.ShouldWarn);
        Assert.Equal(expectedKind, result.Kind);
        Assert.True(result.RecommendedDifficulty > 0);
        Assert.Equal(2428, result.CurrentDifficulty);
    }

    [Theory]
    [InlineData(0.09)]
    [InlineData(0.0959)]
    [InlineData(0.12)]
    public void Evaluate_DoesNotWarnInsideInclusiveTargetBand(double sharesPerSecond)
    {
        var result = ExpertDifficultyAdvisor.Evaluate(MiningDifficultyMode.Fixed, 1800, 180,
            sharesPerSecond, sharesPerSecond, 2428, profile);

        Assert.False(result.ShouldWarn);
    }
}
