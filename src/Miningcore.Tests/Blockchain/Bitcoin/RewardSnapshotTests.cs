using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class RewardSnapshotTests
{
    [Fact]
    public void CloneWithMflexIdTag_PreservesSameImmutableRewardSnapshot()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Dual, "fb-address", "mflex-address");
        var job = new BitcoinJob();
        job.SetRewardSnapshot(snapshot);

        var clone = job.CloneWithMflexIdTag(new byte[12]);

        Assert.Same(snapshot, clone.RewardSnapshot);
        Assert.Equal("mflex-address", clone.RewardSnapshot.ParentMflexAddress);
    }

    [Fact]
    public void WorkerSnapshot_CannotBeChangedThroughJobClone()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-treasury");
        var worker = new BitcoinWorkerContext { RewardSnapshot = snapshot };
        var job = new BitcoinJob();
        job.SetRewardSnapshot(worker.RewardSnapshot);

        var clone = job.CloneWithMflexIdTag(new byte[12]);
        worker.RewardSnapshot = new RewardSnapshot(MergeMiningPayoutMode.LegacyMflex, null, "other");

        Assert.Same(snapshot, clone.RewardSnapshot);
        Assert.Equal("fb-address", clone.RewardSnapshot.FbAddress);
    }
}
