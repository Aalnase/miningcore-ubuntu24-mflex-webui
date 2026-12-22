using System.Data;
using Miningcore.Persistence.Model;

namespace Miningcore.Persistence.Repositories;

public interface IPayoutOutboxRepository
{
    Task<PayoutOutboxPrepareResult> PrepareAsync(IDbConnection con, PayoutOutboxIntent intent,
        IReadOnlyList<PayoutBalanceReservation> reservations, CancellationToken ct);
    Task<PayoutBroadcastClaim> TryClaimBroadcastAsync(IDbConnection con, string batchKey,
        PayoutSideEffectIdentity sideEffectIdentity,
        IReadOnlyList<PayoutBalanceReservation> reservations, string paymentGeneration,
        string claimOwner, TimeSpan claimLease, CancellationToken ct);
    Task BeginBroadcastAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct);
    Task CheckpointBroadcastCandidateAsync(IDbConnection con, string batchKey, string transactionId,
        PayoutBroadcastClaim claim, CancellationToken ct);
    Task MarkIdentityMismatchAsync(IDbConnection con, string batchKey, CancellationToken ct);
    Task MarkIdentityMismatchAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct);
    Task MarkBroadcastAsync(IDbConnection con, string batchKey, string transactionId,
        PayoutBroadcastClaim claim, CancellationToken ct);
    Task ReleaseBroadcastClaimAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct);
    Task MarkUnknownAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct);
    Task AttachVerifiedBroadcastAsync(IDbConnection con, string batchKey,
        PayoutOutboxStatus expectedStatus, DateTime expectedUpdated, string transactionId,
        string proof, string requestHash, string actor, CancellationToken ct);
    Task AbandonAmbiguousBroadcastAsync(IDbConnection con, string batchKey,
        PayoutOutboxStatus expectedStatus, DateTime expectedUpdated, string proof, string requestHash, string actor,
        CancellationToken ct);

    Task<PayoutOutboxRecord> GetOpenAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<PayoutOutboxRecord> GetByBatchKeyAsync(IDbConnection con, string batchKey, CancellationToken ct);
    Task<DateTime?> GetLastCompletedAsync(IDbConnection con, string poolId, CancellationToken ct);
    Task<string> GetTransactionIdAsync(IDbConnection con, string batchKey, CancellationToken ct);
    Task MarkCompletedAsync(IDbConnection con, IDbTransaction tx, string batchKey, string transactionId,
        CancellationToken ct);
}
