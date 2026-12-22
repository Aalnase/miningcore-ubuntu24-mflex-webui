using System;
using System.Collections.Generic;
using Miningcore.Mining;

namespace Miningcore.Stratum
{
    public class WorkerConnectionInfo
    {
        public string PoolId { get; init; } = default!;
        public string ConnectionId { get; init; } = default!;
        public string Miner { get; set; } = default!;
        public string Worker { get; set; } = default!;
        public int Port { get; init; }
        public DateTime Created { get; init; } = DateTime.UtcNow;
        public MiningDifficultyMode DifficultyMode { get; set; }
        public double CurrentDifficulty { get; set; }
        public long AcceptedShares { get; set; }
        public long RejectedShares { get; set; }
        public double CurrentSharesPerSecond { get; set; }
        public double SmoothedSharesPerSecond { get; set; }

        internal object SyncRoot { get; } = new();
        internal Queue<DateTime> AcceptedShareTimes { get; } = new();

        /// <summary>
        /// Letzte Aktivität (z.B. letzter Share oder Ping).
        /// </summary>
        public DateTime LastActivity { get; set; } = DateTime.UtcNow;
    }

    public class PortStats
    {
        public int Port { get; init; }

        /// <summary>
        /// Number of active TCP stratum connections on this port.
        /// </summary>
        public int Connections { get; init; }

        /// <summary>
        /// Backward-compatible alias for Connections.
        /// </summary>
        public int ActiveWorkers { get; init; }

        public int UniqueMiners { get; init; }
        public int UniqueWorkers { get; init; }
    }
}
