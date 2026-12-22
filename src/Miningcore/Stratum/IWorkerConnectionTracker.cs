using System.Collections.Generic;
using Miningcore.Mining;

namespace Miningcore.Stratum
{
    public interface IWorkerConnectionTracker
    {
        void RegisterConnection(string poolId, string connectionId, int port);
        void SetIdentity(string poolId, string connectionId, string miner, string worker);
        void UpdateActivity(string poolId, string connectionId);
        void SetMiningState(string poolId, string connectionId, MiningDifficultyMode mode, double difficulty);
        void UpdateDifficulty(string poolId, string connectionId, double difficulty);
        void RecordShare(string poolId, string connectionId, bool accepted);
        void UnregisterConnection(string poolId, string connectionId);

        IReadOnlyList<WorkerConnectionInfo> GetActiveConnections(string poolId);
        IReadOnlyList<PortStats> GetPortStats(string poolId);
    }
}
