using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Miningcore.Mining;
using Miningcore.Time;

namespace Miningcore.Stratum
{
    public class WorkerConnectionTracker : IWorkerConnectionTracker
    {
        public WorkerConnectionTracker(IMasterClock clock)
        {
            this.clock = clock;
        }

        private const int MaxTrackedShareTimes = 8192;
        private static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SmoothedWindow = TimeSpan.FromMinutes(30);
        private readonly IMasterClock clock;

        // Key: poolId:connectionId
        private readonly ConcurrentDictionary<string, WorkerConnectionInfo> _connections
            = new ConcurrentDictionary<string, WorkerConnectionInfo>();

        private static string BuildKey(string poolId, string connectionId)
            => $"{poolId}:{connectionId}";

        public void RegisterConnection(string poolId, string connectionId, int port)
        {
            var key = BuildKey(poolId, connectionId);

            var info = new WorkerConnectionInfo
            {
                PoolId = poolId,
                ConnectionId = connectionId,
                Port = port,
                Miner = string.Empty,
                Worker = string.Empty,
                Created = clock.Now,
                LastActivity = clock.Now
            };

            _connections[key] = info;
        }

        public void SetIdentity(string poolId, string connectionId, string miner, string worker)
        {
            var key = BuildKey(poolId, connectionId);

            if (_connections.TryGetValue(key, out var info))
            {
                info.Miner = miner ?? string.Empty;
                info.Worker = worker ?? string.Empty;
                info.LastActivity = clock.Now;
            }
        }

        public void UpdateActivity(string poolId, string connectionId)
        {
            var key = BuildKey(poolId, connectionId);

            if (_connections.TryGetValue(key, out var info))
            {
                info.LastActivity = clock.Now;
            }
        }

        public void SetMiningState(string poolId, string connectionId, MiningDifficultyMode mode, double difficulty)
        {
            if(_connections.TryGetValue(BuildKey(poolId, connectionId), out var info))
            {
                lock(info.SyncRoot)
                {
                    info.DifficultyMode = mode;
                    info.CurrentDifficulty = difficulty;
                }
            }
        }

        public void UpdateDifficulty(string poolId, string connectionId, double difficulty)
        {
            if(_connections.TryGetValue(BuildKey(poolId, connectionId), out var info))
            {
                lock(info.SyncRoot)
                    info.CurrentDifficulty = difficulty;
            }
        }

        public void RecordShare(string poolId, string connectionId, bool accepted)
        {
            if(!_connections.TryGetValue(BuildKey(poolId, connectionId), out var info))
                return;

            lock(info.SyncRoot)
            {
                info.LastActivity = clock.Now;

                if(accepted)
                {
                    info.AcceptedShares++;
                    info.AcceptedShareTimes.Enqueue(clock.Now);

                    while(info.AcceptedShareTimes.Count > MaxTrackedShareTimes)
                        info.AcceptedShareTimes.Dequeue();
                }
                else
                    info.RejectedShares++;
            }
        }

        public void UnregisterConnection(string poolId, string connectionId)
        {
            var key = BuildKey(poolId, connectionId);
            _connections.TryRemove(key, out _);
        }

        public IReadOnlyList<WorkerConnectionInfo> GetActiveConnections(string poolId)
        {
            var now = clock.Now;
            // Optional: Inaktive Sessions nach X Minuten rauswerfen
            var maxIdle = TimeSpan.FromMinutes(10);

            var result = _connections.Values
                .Where(x => x.PoolId == poolId &&
                            (now - x.LastActivity) <= maxIdle)
                .Select(x => Snapshot(x, now))
                .ToList();

            return result;
        }

        private static WorkerConnectionInfo Snapshot(WorkerConnectionInfo source, DateTime now)
        {
            lock(source.SyncRoot)
            {
                var recentStart = now - RecentWindow;
                var smoothStart = now - SmoothedWindow;
                var recentCount = source.AcceptedShareTimes.Count(x => x >= recentStart);
                var smoothCount = source.AcceptedShareTimes.Count(x => x >= smoothStart);
                var recentSeconds = Math.Max(1, Math.Min(RecentWindow.TotalSeconds, (now - source.Created).TotalSeconds));
                var smoothSeconds = Math.Max(1, Math.Min(SmoothedWindow.TotalSeconds, (now - source.Created).TotalSeconds));

                return new WorkerConnectionInfo
                {
                    PoolId = source.PoolId,
                    ConnectionId = source.ConnectionId,
                    Miner = source.Miner,
                    Worker = source.Worker,
                    Port = source.Port,
                    Created = source.Created,
                    LastActivity = source.LastActivity,
                    DifficultyMode = source.DifficultyMode,
                    CurrentDifficulty = source.CurrentDifficulty,
                    AcceptedShares = source.AcceptedShares,
                    RejectedShares = source.RejectedShares,
                    CurrentSharesPerSecond = recentCount / recentSeconds,
                    SmoothedSharesPerSecond = smoothCount / smoothSeconds,
                };
            }
        }

        private static string BuildWorkerKey(WorkerConnectionInfo info)
        {
            var miner = info.Miner ?? string.Empty;
            var worker = info.Worker ?? string.Empty;
            return $"{miner}:{worker}";
        }

        public IReadOnlyList<PortStats> GetPortStats(string poolId)
        {
            var workers = GetActiveConnections(poolId);

            var query =
                from w in workers
                group w by w.Port
                into g
                select new PortStats
                {
                    Port = g.Key,
                    Connections = g.Count(),
                    ActiveWorkers = g.Count(), // backward-compatible alias
                    UniqueMiners = g.Select(x => x.Miner).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    UniqueWorkers = g.Where(x => !string.IsNullOrEmpty(x.Miner)).Select(BuildWorkerKey).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                };

            return query.OrderBy(x => x.Port).ToList();
        }
    }
}
