using System;
using Miningcore.Mining;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class WorkerConnectionTrackerTests
{
    [Fact]
    public void Snapshot_SeparatesCurrentAndSmoothedRatesAndRetainsFixedMode()
    {
        var clock = new MockMasterClock { CurrentTime = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc) };
        var tracker = new WorkerConnectionTracker(clock);
        tracker.RegisterConnection("digibyte", "c1", 4135);
        tracker.SetIdentity("digibyte", "c1", "miner", "worker");
        tracker.SetMiningState("digibyte", "c1", MiningDifficultyMode.Fixed, 242800);

        for(var i = 0; i < 74; i++)
        {
            clock.CurrentTime = clock.CurrentTime.AddSeconds(1800d / 74d);
            tracker.RecordShare("digibyte", "c1", true);
        }
        tracker.RecordShare("digibyte", "c1", false);

        var snapshot = Assert.Single(tracker.GetActiveConnections("digibyte"));
        Assert.Equal(MiningDifficultyMode.Fixed, snapshot.DifficultyMode);
        Assert.Equal(242800, snapshot.CurrentDifficulty);
        Assert.Equal(74, snapshot.AcceptedShares);
        Assert.Equal(1, snapshot.RejectedShares);
        Assert.InRange(snapshot.SmoothedSharesPerSecond, 0.040, 0.042);
        Assert.InRange(snapshot.CurrentSharesPerSecond, 0.039, 0.044);
    }
}
