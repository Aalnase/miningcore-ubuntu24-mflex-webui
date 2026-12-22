using System;
using System.Net;
using Miningcore.Configuration;
using Miningcore.Stratum;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class StratumConnectionRateLimiterTests
{
    [Fact]
    public void TryAcquire_IsolatedByPortAndClientIpAndRecoversAfterWindow()
    {
        var limiter = new StratumConnectionRateLimiter();
        var config = new StratumConnectionRateLimitConfig { WindowSeconds = 10, MaxConnectionsPerIp = 2 };
        var now = new DateTime(2026, 8, 5, 0, 0, 0, DateTimeKind.Utc);
        var first = IPAddress.Parse("192.0.2.10");
        var second = IPAddress.Parse("192.0.2.11");

        Assert.True(limiter.TryAcquire(4132, first, config, now));
        Assert.True(limiter.TryAcquire(4132, first, config, now.AddSeconds(1)));
        Assert.False(limiter.TryAcquire(4132, first, config, now.AddSeconds(2)));
        Assert.True(limiter.TryAcquire(4133, first, config, now.AddSeconds(2)));
        Assert.True(limiter.TryAcquire(4132, second, config, now.AddSeconds(2)));
        Assert.True(limiter.TryAcquire(4132, first, config, now.AddSeconds(11)));
    }
}
