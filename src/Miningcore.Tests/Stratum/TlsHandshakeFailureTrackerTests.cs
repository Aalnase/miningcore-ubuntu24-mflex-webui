using System;
using System.Net;
using Miningcore.Stratum;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class TlsHandshakeFailureTrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress A = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress B = IPAddress.Parse("192.0.2.11");

    [Fact]
    public void SingleFailureDoesNotBan()
    {
        var tracker = new TlsHandshakeFailureTracker();

        Assert.False(tracker.RegisterFailure(A, T0, 5, TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void BansWhenThresholdReachedWithinWindow()
    {
        var tracker = new TlsHandshakeFailureTracker();
        var window = TimeSpan.FromMinutes(10);

        for(var i = 0; i < 4; i++)
            Assert.False(tracker.RegisterFailure(A, T0.AddMinutes(i), 5, window));

        Assert.True(tracker.RegisterFailure(A, T0.AddMinutes(4), 5, window));
    }

    [Fact]
    public void FailuresOutsideWindowExpire()
    {
        var tracker = new TlsHandshakeFailureTracker();
        var window = TimeSpan.FromMinutes(10);

        for(var i = 0; i < 4; i++)
            Assert.False(tracker.RegisterFailure(A, T0.AddMinutes(i), 5, window));

        // the first failures are older than the window by now, so the fifth one does not ban
        Assert.False(tracker.RegisterFailure(A, T0.AddMinutes(12), 5, window));
    }

    [Fact]
    public void CountsAreIsolatedPerClientIp()
    {
        var tracker = new TlsHandshakeFailureTracker();
        var window = TimeSpan.FromMinutes(10);

        for(var i = 0; i < 4; i++)
            tracker.RegisterFailure(A, T0.AddSeconds(i), 5, window);

        Assert.False(tracker.RegisterFailure(B, T0.AddSeconds(5), 5, window));
        Assert.True(tracker.RegisterFailure(A, T0.AddSeconds(6), 5, window));
    }

    [Fact]
    public void CounterResetsAfterBan()
    {
        var tracker = new TlsHandshakeFailureTracker();
        var window = TimeSpan.FromMinutes(10);

        for(var i = 0; i < 4; i++)
            tracker.RegisterFailure(A, T0.AddSeconds(i), 5, window);
        Assert.True(tracker.RegisterFailure(A, T0.AddSeconds(5), 5, window));

        // after a ban the next single failure starts a fresh count
        Assert.False(tracker.RegisterFailure(A, T0.AddMinutes(4), 5, window));
    }

    [Fact]
    public void ThresholdOneKeepsLegacyBehaviour()
    {
        var tracker = new TlsHandshakeFailureTracker();

        Assert.True(tracker.RegisterFailure(A, T0, 1, TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(7, 7)]
    public void EffectiveThresholdDefaultsAndClamps(int? configured, int expected)
    {
        Assert.Equal(expected, TlsHandshakeFailureTracker.EffectiveThreshold(configured));
    }

    [Theory]
    [InlineData(null, 600)]
    [InlineData(0, 600)]
    [InlineData(30, 30)]
    public void EffectiveWindowDefaults(int? configuredSeconds, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), TlsHandshakeFailureTracker.EffectiveWindow(configuredSeconds));
    }

    [Theory]
    [InlineData(null, 180)]
    [InlineData(0, 180)]
    [InlineData(60, 60)]
    public void EffectiveBanTimeDefaults(int? configuredSeconds, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), TlsHandshakeFailureTracker.EffectiveBanTime(configuredSeconds));
    }
}
