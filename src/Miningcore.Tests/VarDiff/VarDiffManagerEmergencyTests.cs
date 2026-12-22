using System;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Tests.Util;
using Miningcore.VarDiff;
using Xunit;

namespace Miningcore.Tests.VarDiff;

public class VarDiffManagerEmergencyTests
{
    [Fact]
    public void Update_FastShareFloodRetargetsBeforeRegularWindowAndIgnoresMaxDelta()
    {
        var clock = new MockMasterClock { CurrentTime = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc) };
        var options = new VarDiffConfig
        {
            MinDiff = 16,
            MaxDiff = null,
            MaxDelta = 500,
            TargetTime = 10.43,
            RetargetTime = 90,
            VariancePercent = 15,
            FastRetargetShares = 8,
            FastRetargetShareRateMultiplier = 5,
        };
        var context = new WorkerContextBase();
        context.Init(2428, options, clock);

        Assert.Null(VarDiffManager.Update(context, options, clock));

        double? result = null;
        for(var i = 0; i < 8; i++)
        {
            clock.CurrentTime = clock.CurrentTime.AddSeconds(1);
            result = VarDiffManager.Update(context, options, clock) ?? result;
        }

        Assert.NotNull(result);
        Assert.True(result > 2428 + 500, "Emergency retarget must not use the absolute maxDelta cap");
        Assert.InRange(result.Value, 25323, 25325);
    }

    [Fact]
    public void Update_NormalStatisticalBurstDoesNotTriggerEmergencyRetarget()
    {
        var clock = new MockMasterClock { CurrentTime = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc) };
        var options = new VarDiffConfig
        {
            MinDiff = 16,
            TargetTime = 10.43,
            RetargetTime = 90,
            VariancePercent = 15,
            FastRetargetShares = 8,
            FastRetargetShareRateMultiplier = 5,
        };
        var context = new WorkerContextBase();
        context.Init(2428, options, clock);
        Assert.Null(VarDiffManager.Update(context, options, clock));

        for(var i = 0; i < 8; i++)
        {
            clock.CurrentTime = clock.CurrentTime.AddSeconds(3);
            Assert.Null(VarDiffManager.Update(context, options, clock));
        }
    }
}
