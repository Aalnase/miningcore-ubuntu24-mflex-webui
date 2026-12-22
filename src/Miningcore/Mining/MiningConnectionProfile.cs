using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;

namespace Miningcore.Mining;

public enum MiningDifficultyMode
{
    Automatic,
    SmartStart,
    Fixed,
}

public sealed class ExpertDifficultyAssessment
{
    public bool ShouldWarn { get; init; }
    public string Kind { get; init; }
    public double CurrentSharesPerSecond { get; init; }
    public double SmoothedSharesPerSecond { get; init; }
    public double ExpectedSharesPerSecond { get; init; }
    public double CurrentDifficulty { get; init; }
    public long? RecommendedDifficulty { get; init; }
}

public static class ExpertDifficultyAdvisor
{
    public static ExpertDifficultyAssessment Evaluate(MiningDifficultyMode mode, double connectedSeconds,
        long acceptedShares, double currentSharesPerSecond, double smoothedSharesPerSecond,
        double currentDifficulty, PoolMiningProfileConfig profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var result = new ExpertDifficultyAssessment
        {
            CurrentSharesPerSecond = SanitizeRate(currentSharesPerSecond),
            SmoothedSharesPerSecond = SanitizeRate(smoothedSharesPerSecond),
            ExpectedSharesPerSecond = profile.ExpectedSharesPerSecond,
            CurrentDifficulty = currentDifficulty,
        };

        if(mode != MiningDifficultyMode.Fixed ||
            connectedSeconds < profile.ExpertMinimumObservationSeconds &&
            acceptedShares < profile.ExpertMinimumAcceptedShares ||
            result.SmoothedSharesPerSecond >= profile.ExpertMinimumSharesPerSecond &&
            result.SmoothedSharesPerSecond <= profile.ExpertMaximumSharesPerSecond)
            return result;

        if(!double.IsFinite(currentDifficulty) || currentDifficulty <= 0 ||
            result.SmoothedSharesPerSecond <= 0 ||
            !double.IsFinite(profile.HashrateUnitScale) || profile.HashrateUnitScale <= 0)
            return result;

        var observedHashrate = result.SmoothedSharesPerSecond * currentDifficulty * BitcoinConstants.Pow2x32;
        var observedInConfiguredUnit = observedHashrate / profile.HashrateUnitScale;
        long recommended;

        try
        {
            recommended = MiningConnectionProfileCalculator.CalculateDifficulty(observedInConfiguredUnit,
                profile.DifficultyFactor);
        }
        catch(ArgumentOutOfRangeException)
        {
            return result;
        }

        return new ExpertDifficultyAssessment
        {
            ShouldWarn = true,
            Kind = result.SmoothedSharesPerSecond < profile.ExpertMinimumSharesPerSecond ? "low" : "high",
            CurrentSharesPerSecond = result.CurrentSharesPerSecond,
            SmoothedSharesPerSecond = result.SmoothedSharesPerSecond,
            ExpectedSharesPerSecond = result.ExpectedSharesPerSecond,
            CurrentDifficulty = result.CurrentDifficulty,
            RecommendedDifficulty = recommended,
        };
    }

    private static double SanitizeRate(double value) => double.IsFinite(value) && value >= 0 ? value : 0;
}

public static class MiningConnectionProfileCalculator
{
    public static long CalculateDifficulty(double hashrate, double difficultyFactor)
    {
        if(!IsPositiveFinite(hashrate))
            throw new ArgumentOutOfRangeException(nameof(hashrate));
        if(!IsPositiveFinite(difficultyFactor))
            throw new ArgumentOutOfRangeException(nameof(difficultyFactor));

        var result = hashrate * difficultyFactor;
        if(!IsPositiveFinite(result) || result > long.MaxValue)
            throw new OverflowException("Calculated difficulty exceeds the supported range");

        return checked((long) Math.Round(result, MidpointRounding.AwayFromZero));
    }

    public static double CalculateSharesPerSecond(double hashrate, double difficulty,
        double shareMultiplier, double hashrateMultiplier)
    {
        if(!IsPositiveFinite(hashrate))
            throw new ArgumentOutOfRangeException(nameof(hashrate));
        if(!IsPositiveFinite(difficulty))
            throw new ArgumentOutOfRangeException(nameof(difficulty));
        if(!IsPositiveFinite(shareMultiplier))
            throw new ArgumentOutOfRangeException(nameof(shareMultiplier));
        if(!IsPositiveFinite(hashrateMultiplier))
            throw new ArgumentOutOfRangeException(nameof(hashrateMultiplier));

        return hashrate * shareMultiplier /
            (difficulty * BitcoinConstants.Pow2x32 * hashrateMultiplier);
    }

    private static bool IsPositiveFinite(double value) => value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
}

public class PublicMiningEndpoint
{
    public int Port { get; init; }
    public string Class { get; init; }
    public bool Tls { get; init; }
    public string Scheme { get; init; }
    public double Difficulty { get; init; }
    public double MinDiff { get; init; }
}

public class PublicMiningConnectionProfile
{
    public string PoolId { get; init; }
    public string Host { get; init; }
    public string Algorithm { get; init; }
    public string HashrateUnit { get; init; }
    public double HashrateUnitScale { get; init; }
    public double DifficultyFactor { get; init; }
    public double ExpectedSharesPerSecond { get; init; }
    public double ShareInterval { get; init; }
    public double HighEndThreshold { get; init; }
    public PublicMiningEndpoint[] Endpoints { get; init; }
}

public static class MiningConnectionProfilePolicy
{
    private static readonly string[] endpointNames =
    [
        "normal-tcp",
        "normal-tls",
        "high-end-tcp",
        "high-end-tls",
    ];

    public static string[] Validate(PoolConfig pool)
    {
        var errors = new List<string>();
        var profile = pool?.MiningProfile;
        if(profile?.Enabled != true)
            return errors.ToArray();

        RequireText(profile.PublicHost, "publicHost", errors);
        RequireText(profile.Algorithm, "algorithm", errors);
        RequireText(profile.HashrateUnit, "hashrateUnit", errors);
        RequirePositiveFinite(profile.HashrateUnitScale, "hashrateUnitScale", errors);
        RequirePositiveFinite(profile.DifficultyFactor, "difficultyFactor", errors);
        RequirePositiveFinite(profile.ExpectedSharesPerSecond, "expectedSharesPerSecond", errors);
        RequirePositiveFinite(profile.ShareInterval, "shareInterval", errors);
        RequirePositiveFinite(profile.HighEndThreshold, "highEndThreshold", errors);

        if(IsPositiveFinite(profile.ExpectedSharesPerSecond) && IsPositiveFinite(profile.ShareInterval) &&
            Math.Abs(1d / profile.ExpectedSharesPerSecond - profile.ShareInterval) > 0.02d)
            errors.Add("expectedSharesPerSecond and shareInterval are mathematically inconsistent");

        if(pool.Ports?.Count != 4)
        {
            errors.Add("an enabled mining profile requires exactly four listener ports");
            return errors.ToArray();
        }

        var endpoints = pool.Ports
            .Where(x => endpointNames.Contains(x.Value?.Name, StringComparer.Ordinal))
            .ToDictionary(x => x.Value.Name, x => x.Value, StringComparer.Ordinal);

        foreach(var name in endpointNames)
        {
            if(!endpoints.ContainsKey(name))
                errors.Add($"missing required endpoint '{name}'");
        }

        if(errors.Count > 0)
            return errors.ToArray();

        ValidateTransport(endpoints["normal-tcp"], false, "normal-tcp", errors);
        ValidateTransport(endpoints["normal-tls"], true, "normal-tls", errors);
        ValidateTransport(endpoints["high-end-tcp"], false, "high-end-tcp", errors);
        ValidateTransport(endpoints["high-end-tls"], true, "high-end-tls", errors);
        ValidatePair(endpoints["normal-tcp"], endpoints["normal-tls"], "normal", profile, errors);
        ValidatePair(endpoints["high-end-tcp"], endpoints["high-end-tls"], "high-end", profile, errors);

        return errors.ToArray();
    }

    public static PublicMiningConnectionProfile CreatePublicProfile(PoolConfig pool)
    {
        var errors = Validate(pool);
        if(errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors));

        var profile = pool.MiningProfile;
        return new PublicMiningConnectionProfile
        {
            PoolId = pool.Id,
            Host = profile.PublicHost,
            Algorithm = profile.Algorithm,
            HashrateUnit = profile.HashrateUnit,
            HashrateUnitScale = profile.HashrateUnitScale,
            DifficultyFactor = profile.DifficultyFactor,
            ExpectedSharesPerSecond = profile.ExpectedSharesPerSecond,
            ShareInterval = profile.ShareInterval,
            HighEndThreshold = profile.HighEndThreshold,
            Endpoints = pool.Ports.Select(x => new PublicMiningEndpoint
            {
                Port = x.Key,
                Class = x.Value.Name.StartsWith("high-end", StringComparison.Ordinal) ? "high-end" : "normal",
                Tls = x.Value.Tls,
                Scheme = x.Value.Tls ? "stratum+ssl" : "stratum+tcp",
                Difficulty = x.Value.Difficulty,
                MinDiff = x.Value.VarDiff.MinDiff,
            }).OrderBy(x => x.Port).ToArray(),
        };
    }

    private static void ValidateTransport(PoolEndpoint endpoint, bool expectedTls, string name, List<string> errors)
    {
        if(endpoint.Tls != expectedTls)
            errors.Add($"endpoint '{name}' has an invalid TLS setting");
        if(endpoint.TlsAuto)
            errors.Add($"endpoint '{name}' must not use TLS auto-detection");
        if(endpoint.VarDiff?.MaxDelta is > 0)
            errors.Add($"endpoint '{name}' must not configure an absolute maxDelta");
    }

    private static void ValidatePair(PoolEndpoint tcp, PoolEndpoint tls, string endpointClass,
        PoolMiningProfileConfig profile, List<string> errors)
    {
        if(tcp.ListenAddress != tls.ListenAddress || tcp.Difficulty != tls.Difficulty ||
            !Equivalent(tcp.VarDiff, tls.VarDiff))
            errors.Add($"{endpointClass} TCP and TLS endpoints must be identical except for TLS");

        foreach(var endpoint in new[] { tcp, tls })
        {
            if(endpoint.VarDiff == null)
                errors.Add($"{endpointClass} endpoint requires VarDiff");
            else if(Math.Abs(endpoint.VarDiff.TargetTime - profile.ShareInterval) > 0.000001d)
                errors.Add($"{endpointClass} endpoint targetTime must equal the mining profile shareInterval");
        }
    }

    private static bool Equivalent(VarDiffConfig left, VarDiffConfig right)
    {
        if(left == null || right == null)
            return left == right;

        return left.MinDiff == right.MinDiff && left.MaxDiff == right.MaxDiff &&
            left.MaxDelta == right.MaxDelta && left.TargetTime == right.TargetTime &&
            left.RetargetTime == right.RetargetTime && left.VariancePercent == right.VariancePercent &&
            left.FastRetargetShares == right.FastRetargetShares &&
            left.FastRetargetShareRateMultiplier == right.FastRetargetShareRateMultiplier;
    }

    private static void RequireText(string value, string name, List<string> errors)
    {
        if(string.IsNullOrWhiteSpace(value))
            errors.Add($"{name} is required");
    }

    private static void RequirePositiveFinite(double value, string name, List<string> errors)
    {
        if(!IsPositiveFinite(value))
            errors.Add($"{name} must be positive and finite");
    }

    private static bool IsPositiveFinite(double value) => value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
}
