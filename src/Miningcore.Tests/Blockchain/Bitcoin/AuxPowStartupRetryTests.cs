using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class AuxPowStartupRetryTests
{
    private sealed class FakeClock
    {
        public DateTime Now = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        public readonly List<TimeSpan> Delays = new();

        public Task Delay(TimeSpan d, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Delays.Add(d);
            Now += d;
            return Task.CompletedTask;
        }
    }

    private static Task<string> Run(FakeClock clock, Func<int, string> probe, TimeSpan maxWait,
        List<string> notReady = null, CancellationToken ct = default) =>
        AuxPowStartupRetry.WaitUntilReadyAsync(
            (attempt, _) => Task.FromResult(probe(attempt)),
            TimeSpan.FromSeconds(15), maxWait, clock.Delay, () => clock.Now,
            (attempt, reason, waited) => notReady?.Add($"{attempt}:{reason}"), ct);

    [Fact]
    public async Task ReadyOnFirstAttempt_DoesNotWait()
    {
        var clock = new FakeClock();

        Assert.Null(await Run(clock, _ => null, TimeSpan.FromMinutes(30)));
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task RetriesUntilChildIsReady()
    {
        var clock = new FakeClock();
        var log = new List<string>();

        var result = await Run(clock, attempt => attempt < 4 ? "loading block index" : null,
            TimeSpan.FromMinutes(30), log);

        Assert.Null(result);
        Assert.Equal(3, clock.Delays.Count);
        Assert.All(clock.Delays, d => Assert.Equal(TimeSpan.FromSeconds(15), d));
        Assert.Equal(new[] { "1:loading block index", "2:loading block index", "3:loading block index" }, log);
    }

    [Fact]
    public async Task GivesUpAfterMaxWait_ReturnsLastReason()
    {
        var clock = new FakeClock();
        var attempts = 0;

        var result = await Run(clock, attempt => { attempts = attempt; return $"not ready #{attempt}"; },
            TimeSpan.FromMinutes(1));

        Assert.Equal($"not ready #{attempts}", result);
        Assert.True(clock.Now - new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc) <= TimeSpan.FromMinutes(1));
        Assert.Equal(5, attempts);   // t = 0, 15, 30, 45, 60 s
    }

    [Fact]
    public async Task HardFailureIsNotRetried()
    {
        var clock = new FakeClock();
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => AuxPowStartupRetry.WaitUntilReadyAsync(
            (_, _) => { attempts++; throw new InvalidOperationException("chain id mismatch"); },
            TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30), clock.Delay, () => clock.Now, null, CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task CancellationStopsWaiting()
    {
        var clock = new FakeClock();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(clock,
            attempt => { if(attempt == 2) cts.Cancel(); return "loading"; }, TimeSpan.FromMinutes(30), ct: cts.Token));
    }

    [Theory]
    [InlineData(null, 1800)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(120, 120)]
    public void EffectiveMaxWait(int? configured, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), AuxPowStartupRetry.EffectiveMaxWait(configured));
    }

    [Fact]
    public async Task ZeroMaxWait_KeepsLegacySingleAttempt()
    {
        var clock = new FakeClock();
        var attempts = 0;

        var result = await Run(clock, a => { attempts = a; return "down"; }, TimeSpan.Zero);

        Assert.Equal("down", result);
        Assert.Equal(1, attempts);
        Assert.Empty(clock.Delays);
    }
}
