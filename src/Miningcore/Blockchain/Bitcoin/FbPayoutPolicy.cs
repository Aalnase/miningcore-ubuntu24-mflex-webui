using Miningcore.Payments;
using Miningcore.Persistence.Model;
using Miningcore.Configuration;

namespace Miningcore.Blockchain.Bitcoin;

public static class FbPayoutPolicy
{
    public const long SatoshisPerCoin = 100_000_000;
    public const decimal MinimumPayout = 1m;

    public static bool IsEligible(RewardSnapshot snapshot) =>
        snapshot?.Mode is MergeMiningPayoutMode.Fb or MergeMiningPayoutMode.Dual &&
        !string.IsNullOrWhiteSpace(snapshot.FbAddress);

    public static bool IsPaymentProcessingEnabled(PoolConfig pool) =>
        pool?.Enabled == true && pool.PaymentProcessing?.Enabled == true;

    public static decimal ToCoins(long satoshis)
    {
        if(satoshis <= 0)
            throw new ArgumentOutOfRangeException(nameof(satoshis));

        return satoshis / (decimal) SatoshisPerCoin;
    }

    public static bool MatchesWalletReward(long expectedSatoshis, decimal walletAmount)
    {
        if(expectedSatoshis <= 0)
            return false;

        var scaled = walletAmount * SatoshisPerCoin;
        return scaled == decimal.Truncate(scaled) && scaled == expectedSatoshis;
    }

    public static bool HasCurrentCoverage(IReadOnlyList<PayoutOutboxOutput> outputs,
        IReadOnlyList<Balance> balances) =>
        outputs != null && balances != null && outputs.All(output =>
            balances.Any(balance => string.Equals(balance.Address, output.Address,
                StringComparison.Ordinal) && balance.Amount >= output.Amount));
}
