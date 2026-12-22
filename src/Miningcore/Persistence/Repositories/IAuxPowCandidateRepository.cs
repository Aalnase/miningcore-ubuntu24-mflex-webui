using System.Data;
using Miningcore.Persistence.Model;

namespace Miningcore.Persistence.Repositories;

public interface IAuxPowCandidateRepository
{
    Task<bool> IsReadyAsync(IDbConnection con, CancellationToken ct);
    Task<AuxPowCandidatePrepareResult> PrepareAsync(IDbConnection con, AuxPowCandidate candidate, CancellationToken ct);
    Task<long?> ClaimPreparedAsync(IDbConnection con, string operationKey, string claimOwner,
        TimeSpan claimLease, CancellationToken ct);
    Task<bool> RenewClaimAsync(IDbConnection con, string operationKey, string claimOwner, long claimGeneration,
        TimeSpan claimLease, CancellationToken ct);
    Task<AuxPowCandidate[]> ClaimRecoverableAsync(IDbConnection con, string poolId, string parentNetworkId,
        string parentDaemonId, string auxiliaryChain, int auxiliaryChainId, string auxiliaryNetworkId,
        string auxiliaryDaemonId, string claimOwner,
        TimeSpan staleGrace, TimeSpan claimLease, CancellationToken ct);
    Task<bool> SetStatusAsync(IDbConnection con, string operationKey, AuxPowCandidateStatus status, CancellationToken ct);
    Task<bool> SetClaimedStatusAsync(IDbConnection con, string operationKey, string claimOwner,
        long claimGeneration, AuxPowCandidateStatus status, CancellationToken ct);
}
