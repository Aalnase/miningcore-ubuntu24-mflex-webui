using Miningcore.Blockchain.Bitcoin;
using System.Globalization;
using System.Text;

namespace Miningcore.Persistence.Model;

public enum AuxPowCandidateStatus
{
    Prepared,
    Accepted,
    Rejected,
    Unknown,
}

public enum AuxPowCandidatePrepareResult
{
    Inserted,
    ExistingPrepared,
    ExistingAccepted,
    ExistingRejected,
    ExistingUnknown,
    Conflict,
}

public class AuxPowCandidate
{
    public string RewardSnapshotKey => CreateRewardSnapshotKey(RewardSnapshot);
    public string OperationKey => CreateOperationKey(PoolId, ParentNetworkId, ParentDaemonId,
        AuxiliaryChain, AuxiliaryChainId, AuxiliaryNetworkId, AuxiliaryDaemonId, BlockHash,
        ParentBlockHash, AuxPowPayloadHash, CoinbaseValue, RewardSnapshotKey);
    public string PoolId { get; init; }
    public string ParentNetworkId { get; init; }
    public string ParentDaemonId { get; init; }
    public string AuxiliaryChain { get; init; }
    public int AuxiliaryChainId { get; init; }
    public string AuxiliaryNetworkId { get; init; }
    public string AuxiliaryDaemonId { get; init; }
    public string BlockHash { get; init; }
    public string ParentBlockHash { get; init; }
    public string AuxPowPayload { get; init; }
    public string AuxPowPayloadHash { get; init; }
    public long CoinbaseValue { get; init; }
    public RewardSnapshot RewardSnapshot { get; init; }
    public long ClaimGeneration { get; init; }
    public DateTime Created { get; init; }

    public static string CreateOperationKey(string poolId, string parentNetworkId, string parentDaemonId,
        string auxiliaryChain, int auxiliaryChainId, string auxiliaryNetworkId, string auxiliaryDaemonId,
        string blockHash, string parentBlockHash, string auxPowPayloadHash,
        long coinbaseValue, string rewardSnapshotKey)
    {
        if(auxiliaryChainId <= 0)
            throw new InvalidOperationException("AuxPoW chain identity is invalid");

        var components = new[]
        {
            poolId,
            parentNetworkId,
            parentDaemonId,
            auxiliaryChain,
            auxiliaryChainId.ToString(CultureInfo.InvariantCulture),
            auxiliaryNetworkId,
            auxiliaryDaemonId,
            blockHash,
            parentBlockHash,
            auxPowPayloadHash,
            coinbaseValue.ToString(CultureInfo.InvariantCulture),
            rewardSnapshotKey,
        };
        if(components.Any(string.IsNullOrEmpty))
            throw new InvalidOperationException("AuxPoW operation identity is incomplete");

        return string.Concat(components.Select(value =>
            string.Concat(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture), ":", value)));
    }

    public static string CreateRewardSnapshotKey(RewardSnapshot snapshot)
    {
        if(snapshot == null)
            throw new InvalidOperationException("AuxPoW reward snapshot is missing");

        var components = new[]
        {
            Convert.ToInt32(snapshot.Mode).ToString(CultureInfo.InvariantCulture),
            snapshot.FbAddress ?? string.Empty,
            snapshot.ParentMflexAddress ?? string.Empty,
        };
        return string.Concat(components.Select(value =>
            string.Concat(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture), ":", value)));
    }
}
