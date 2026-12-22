using System;
using System.Collections.Generic;
using System.Linq;
using Miningcore.Configuration;
using Miningcore.Mining;
using Xunit;

namespace Miningcore.Tests.Mining;

public class MiningConnectionProfileTests
{
    [Theory]
    [InlineData(1d, 2428L)]
    [InlineData(5.712d, 13869L)]
    [InlineData(100d, 242800L)]
    [InlineData(1000d, 2428000L)]
    public void DgbSha256Difficulty_UsesConfiguredFactor(double hashrateThs, long expected)
    {
        Assert.Equal(expected, MiningConnectionProfileCalculator.CalculateDifficulty(hashrateThs, 2428d));
    }

    [Theory]
    [InlineData(1d)]
    [InlineData(100d)]
    [InlineData(1000d)]
    public void DgbSha256Difficulty_TargetsConsistentShareRate(double hashrateThs)
    {
        var difficulty = MiningConnectionProfileCalculator.CalculateDifficulty(hashrateThs, 2428d);
        var sharesPerSecond = MiningConnectionProfileCalculator.CalculateSharesPerSecond(
            hashrateThs * 1_000_000_000_000d, difficulty, 1d, 1d);

        Assert.InRange(sharesPerSecond, 0.09588d, 0.09591d);
        Assert.InRange(1d / sharesPerSecond, 10.42d, 10.44d);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void DifficultyCalculation_RejectsInvalidHashrate(double value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MiningConnectionProfileCalculator.CalculateDifficulty(value, 2428d));
    }

    [Fact]
    public void DgbPilot_RequiresExactlyFourSymmetricEndpoints()
    {
        var pool = BuildDgbPool();

        var errors = MiningConnectionProfilePolicy.Validate(pool);

        Assert.Empty(errors);
        var profile = MiningConnectionProfilePolicy.CreatePublicProfile(pool);
        Assert.Equal(4, profile.Endpoints.Length);
        Assert.Equal(4132, profile.Endpoints.Single(x => x.Class == "normal" && !x.Tls).Port);
        Assert.Equal(4133, profile.Endpoints.Single(x => x.Class == "normal" && x.Tls).Port);
        Assert.Equal(4134, profile.Endpoints.Single(x => x.Class == "high-end" && !x.Tls).Port);
        Assert.Equal(4135, profile.Endpoints.Single(x => x.Class == "high-end" && x.Tls).Port);
    }

    [Fact]
    public void DgbPilot_RejectsTlsPairDifficultyDrift()
    {
        var pool = BuildDgbPool();
        pool.Ports[4133].Difficulty = 1024;

        var errors = MiningConnectionProfilePolicy.Validate(pool);

        Assert.Contains(errors, x => x.Contains("normal", StringComparison.OrdinalIgnoreCase) &&
            x.Contains("identical", StringComparison.OrdinalIgnoreCase));
    }

    private static PoolConfig BuildDgbPool()
    {
        static PoolEndpoint Endpoint(string name, double difficulty, double minDiff, bool tls) => new()
        {
            Name = name,
            ListenAddress = "0.0.0.0",
            Difficulty = difficulty,
            Tls = tls,
            TlsPfxFile = tls ? "/etc/miningcore/tls/stratum.pfx" : null,
            TlsPfxPassword = tls ? "secret" : null,
            VarDiff = new VarDiffConfig
            {
                MinDiff = minDiff,
                MaxDiff = null,
                MaxDelta = null,
                TargetTime = 10.43,
                RetargetTime = 90,
                VariancePercent = 15,
                FastRetargetShares = 8,
                FastRetargetShareRateMultiplier = 5,
            },
        };

        return new PoolConfig
        {
            Id = "digibyte",
            Coin = "digibyte-sha256",
            Enabled = true,
            MiningProfile = new PoolMiningProfileConfig
            {
                Enabled = true,
                PublicHost = "eu.go-poolmining.com",
                Algorithm = "SHA256d",
                HashrateUnit = "TH/s",
                HashrateUnitScale = 1_000_000_000_000d,
                DifficultyFactor = 2428d,
                ExpectedSharesPerSecond = 0.0959d,
                ShareInterval = 10.43d,
                HighEndThreshold = 50d,
            },
            Ports = new Dictionary<int, PoolEndpoint>
            {
                [4132] = Endpoint("normal-tcp", 2428, 16, false),
                [4133] = Endpoint("normal-tls", 2428, 16, true),
                [4134] = Endpoint("high-end-tcp", 242800, 121400, false),
                [4135] = Endpoint("high-end-tls", 242800, 121400, true),
            },
        };
    }
}
