using System.Collections.Concurrent;
using System.Net;

namespace Miningcore.Stratum;

/// <summary>
/// Counts failed TLS handshakes per client IP so that a single aborted handshake (flaky link, NAT
/// failover, port scanner) does not ban every miner behind that IP. Only repeated failures within a
/// sliding window lead to a ban.
/// </summary>
public sealed class TlsHandshakeFailureTracker
{
    public const int DefaultThreshold = 5;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultBanTime = TimeSpan.FromMinutes(3);

    private const int MaxTrackedAddresses = 10000;
    private readonly ConcurrentDictionary<string, Queue<DateTime>> failures = new();

    public static int EffectiveThreshold(int? configured) =>
        configured is null ? DefaultThreshold : Math.Max(1, configured.Value);

    public static TimeSpan EffectiveWindow(int? configuredSeconds) =>
        configuredSeconds is > 0 ? TimeSpan.FromSeconds(configuredSeconds.Value) : DefaultWindow;

    public static TimeSpan EffectiveBanTime(int? configuredSeconds) =>
        configuredSeconds is > 0 ? TimeSpan.FromSeconds(configuredSeconds.Value) : DefaultBanTime;

    /// <summary>
    /// Records one failed handshake and returns true when the address should be banned now.
    /// The counter for that address is reset when a ban is returned.
    /// </summary>
    public bool RegisterFailure(IPAddress address, DateTime now, int threshold, TimeSpan window)
    {
        if(threshold <= 1)
            return true;

        var key = address.ToString();

        if(failures.Count > MaxTrackedAddresses)
            Prune(now, window);

        var queue = failures.GetOrAdd(key, _ => new Queue<DateTime>());
        var cutoff = now - window;

        lock(queue)
        {
            while(queue.Count > 0 && queue.Peek() <= cutoff)
                queue.Dequeue();

            queue.Enqueue(now);

            if(queue.Count < threshold)
                return false;

            queue.Clear();
        }

        failures.TryRemove(key, out _);
        return true;
    }

    private void Prune(DateTime now, TimeSpan window)
    {
        var cutoff = now - window;

        foreach(var (key, queue) in failures)
        {
            bool stale;

            lock(queue)
                stale = queue.Count == 0 || queue.Last() <= cutoff;

            if(stale)
                failures.TryRemove(key, out _);
        }
    }
}
