namespace Miningcore.Blockchain.Bitcoin;

/// <summary>
/// Bounded wait for an AuxPoW child daemon during pool startup. After a host reboot the child node
/// (e.g. fractald) can take minutes to load its block index and wallet; without a retry the first
/// failed probe aborted the whole cluster. Hard failures (identity / chain-id mismatches) are thrown
/// by the probe and are never retried.
/// </summary>
internal static class AuxPowStartupRetry
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(30);

    public static TimeSpan EffectiveMaxWait(int? configuredSeconds) =>
        configuredSeconds is null ? DefaultMaxWait : TimeSpan.FromSeconds(Math.Max(0, configuredSeconds.Value));

    /// <summary>
    /// Runs <paramref name="probe"/> until it returns null (ready) or <paramref name="maxWait"/> has elapsed.
    /// The probe returns a not-ready reason for transient conditions and throws for hard failures.
    /// </summary>
    /// <returns>null when ready, otherwise the last not-ready reason</returns>
    public static async Task<string> WaitUntilReadyAsync(
        Func<int, CancellationToken, Task<string>> probe,
        TimeSpan interval, TimeSpan maxWait,
        Func<TimeSpan, CancellationToken, Task> delay, Func<DateTime> now,
        Action<int, string, TimeSpan> onNotReady, CancellationToken ct)
    {
        var start = now();

        for(var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var reason = await probe(attempt, ct);
            if(reason == null)
                return null;

            var waited = now() - start;
            if(waited + interval > maxWait)
                return reason;

            onNotReady?.Invoke(attempt, reason, waited);
            await delay(interval, ct);
        }
    }
}
