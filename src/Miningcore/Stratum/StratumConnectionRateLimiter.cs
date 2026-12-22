using System.Collections.Concurrent;
using System.Net;
using Miningcore.Configuration;

namespace Miningcore.Stratum;

public sealed class StratumConnectionRateLimiter
{
    private readonly ConcurrentDictionary<string, Queue<DateTime>> windows = new();

    public bool TryAcquire(int port, IPAddress address, StratumConnectionRateLimitConfig config, DateTime now)
    {
        if(config == null)
            return true;
        if(config.WindowSeconds <= 0 || config.MaxConnectionsPerIp <= 0)
            return false;

        var key = $"{port}:{address}";
        var queue = windows.GetOrAdd(key, _ => new Queue<DateTime>());
        var threshold = now.AddSeconds(-config.WindowSeconds);

        lock(queue)
        {
            while(queue.Count > 0 && queue.Peek() <= threshold)
                queue.Dequeue();

            if(queue.Count >= config.MaxConnectionsPerIp)
                return false;

            queue.Enqueue(now);
            return true;
        }
    }
}
