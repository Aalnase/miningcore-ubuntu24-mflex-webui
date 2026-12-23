using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;

namespace Miningcore.Payments;

/// <summary>
/// Pool fee changes apply by the time a block was FOUND, not when it is confirmed or credited:
/// blocks found before a fee change keep the fee that was announced when they were mined.
/// </summary>
public static class PoolFeeSchedule
{
    public const long SatoshisPerCoin = 100_000_000;

    public static DateTime AsUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Unspecified => DateTime.SpecifyKind(t, DateTimeKind.Utc),   // DB timestamps are UTC
        _ => t.ToUniversalTime(),
    };

    /// <summary>Reward recipient percentage for a parent-chain block found at <paramref name="blockCreated"/>.</summary>
    public static decimal RecipientPercentage(RewardRecipient recipient, DateTime blockCreated)
    {
        if(recipient.PercentageEffectiveFrom is not { } from)
            return recipient.Percentage;

        if(recipient.PreviousPercentage is not { } previous)
            throw new InvalidOperationException(
                $"Reward recipient {recipient.Address}: percentageEffectiveFrom requires previousPercentage");

        return AsUtc(blockCreated) < AsUtc(from) ? previous : recipient.Percentage;
    }

    /// <summary>Pool fee (percent) on an FB merged-mining reward of a candidate created at <paramref name="candidateCreated"/>.</summary>
    public static decimal FbFeePercent(FbFirstPayoutConfig config, DateTime candidateCreated)
    {
        var fee = config?.PoolFeePercent ?? 0m;
        if(fee == 0m)
            return 0m;

        if(config.PoolFeeEffectiveFrom is { } from && AsUtc(candidateCreated) < AsUtc(from))
            return 0m;

        return fee;
    }

    /// <summary>FB amount credited to the finder after the pool fee, floored to whole satoshis.</summary>
    public static decimal FbNetCoins(long satoshis, decimal feePercent)
    {
        if(feePercent < 0m || feePercent >= 100m)
            throw new ArgumentOutOfRangeException(nameof(feePercent));

        var net = decimal.Floor(satoshis * (100m - feePercent) / 100m);
        return net / SatoshisPerCoin;
    }
}
