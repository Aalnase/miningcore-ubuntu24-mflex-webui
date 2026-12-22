using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using System.Security.Cryptography;
using System.Text;

namespace Miningcore.Blockchain.Bitcoin;

public sealed class AuxPowCandidateSubmitter
{
    public AuxPowCandidateSubmitter(IConnectionFactory cf, IAuxPowCandidateRepository repository,
        TimeSpan? claimLease = null, TimeSpan? operationTimeout = null)
    {
        this.cf = cf;
        this.repository = repository;
        ClaimLease = claimLease ?? TimeSpan.FromMinutes(5);
        this.operationTimeout = operationTimeout ?? TimeSpan.FromMinutes(4);
        if(this.operationTimeout <= TimeSpan.Zero || ClaimLease <= this.operationTimeout)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout),
                "AuxPoW operation timeout must be positive and shorter than the claim lease");
    }

    private readonly IConnectionFactory cf;
    private readonly IAuxPowCandidateRepository repository;
    private readonly TimeSpan operationTimeout;

    public TimeSpan ClaimLease { get; }

    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        using var con = await cf.OpenConnectionAsync();
        return await repository.IsReadyAsync(con, ct);
    }

    public async Task<AuxPowCandidatePrepareResult> PrepareAsync(AuxPowCandidate candidate, string auxPowHex,
        CancellationToken ct)
    {
        ValidatePayload(candidate, auxPowHex);
        using var con = await cf.OpenConnectionAsync();
        var result = await repository.PrepareAsync(con, candidate, ct);
        if(result == AuxPowCandidatePrepareResult.Conflict)
            throw new InvalidOperationException($"Conflicting AuxPoW candidate for block hash {candidate.BlockHash}");
        return result;
    }

    public async Task<AuxPowCandidateStatus> SubmitPreparedAsync(AuxPowCandidate candidate,
        Func<string, string, CancellationToken, Task<bool?>> submit,
        Func<string, CancellationToken, Task<bool?>> isKnown,
        string auxPowHex,
        CancellationToken ct)
    {
        ValidatePayload(candidate, auxPowHex);

        var claimOwner = $"live-{Guid.NewGuid():N}";
        long claimGeneration;
        using(var con = await cf.OpenConnectionAsync())
        {
            var claimed = await repository.ClaimPreparedAsync(con, candidate.OperationKey, claimOwner,
                ClaimLease, ct);
            if(!claimed.HasValue)
                throw new InvalidOperationException(
                    $"AuxPoW candidate {candidate.BlockHash} could not be claimed before submission");
            claimGeneration = claimed.Value;
        }

        try
        {
            var status = await WithClaimLeaseAsync(candidate.OperationKey, claimOwner, claimGeneration,
                async operationCt =>
                {
                    var knownBeforeSubmit = await isKnown(candidate.BlockHash, operationCt);
                    if(knownBeforeSubmit != false)
                        return knownBeforeSubmit == true
                            ? AuxPowCandidateStatus.Accepted
                            : AuxPowCandidateStatus.Unknown;

                    var submitted = await submit(candidate.BlockHash, auxPowHex, operationCt);
                    if(submitted != true)
                    {
                        var knownAfterSubmit = await isKnown(candidate.BlockHash, operationCt);
                        if(knownAfterSubmit == true)
                            submitted = true;
                        else if(knownAfterSubmit == null)
                            submitted = null;
                    }

                    return submitted switch
                    {
                        true => AuxPowCandidateStatus.Accepted,
                        false => AuxPowCandidateStatus.Rejected,
                        null => AuxPowCandidateStatus.Unknown,
                    };
                }, ct);
            await StoreClaimedStatus(candidate, claimOwner, claimGeneration, status);
            return status;
        }
        catch
        {
            await StoreClaimedStatus(candidate, claimOwner, claimGeneration, AuxPowCandidateStatus.Unknown);
            throw;
        }
    }

    public async Task<AuxPowCandidateStatus> SubmitAsync(AuxPowCandidate candidate,
        Func<string, string, CancellationToken, Task<bool?>> submit,
        Func<string, CancellationToken, Task<bool?>> isKnown,
        string auxPowHex,
        CancellationToken ct)
    {
        var prepareResult = await PrepareAsync(candidate, auxPowHex, ct);
        return prepareResult switch
        {
            AuxPowCandidatePrepareResult.Inserted or AuxPowCandidatePrepareResult.ExistingPrepared =>
                await SubmitPreparedAsync(candidate, submit, isKnown, auxPowHex, ct),
            AuxPowCandidatePrepareResult.ExistingAccepted => AuxPowCandidateStatus.Accepted,
            AuxPowCandidatePrepareResult.ExistingRejected => AuxPowCandidateStatus.Rejected,
            AuxPowCandidatePrepareResult.ExistingUnknown => AuxPowCandidateStatus.Unknown,
            _ => throw new InvalidOperationException($"Unexpected AuxPoW prepare result {prepareResult}"),
        };
    }

    internal Task<AuxPowCandidateStatus> SubmitAsync(AuxPowCandidate candidate,
        Func<string, string, CancellationToken, Task<bool?>> submit,
        Func<string, CancellationToken, Task<bool?>> isKnown,
        CancellationToken ct) => SubmitAsync(candidate, submit, isKnown, candidate.AuxPowPayload, ct);

    public async Task<AuxPowCandidateStatus> RecoverAsync(AuxPowCandidate candidate,
        Func<string, CancellationToken, Task<bool?>> isKnown,
        string claimOwner,
        CancellationToken ct)
    {
        ValidatePayload(candidate, candidate.AuxPowPayload);

        try
        {
            var status = await WithClaimLeaseAsync(candidate.OperationKey, claimOwner,
                candidate.ClaimGeneration, async operationCt =>
                {
                    var known = await isKnown(candidate.BlockHash, operationCt);
                    // A stale prepared/unknown row may represent a request that reached the
                    // daemon before the worker crashed. A negative lookup is not proof that no
                    // side effect occurred, so recovery may reconcile acceptance but must never
                    // automatically submit the persisted payload again.
                    return known == true
                        ? AuxPowCandidateStatus.Accepted
                        : AuxPowCandidateStatus.Unknown;
                }, ct);
            await StoreClaimedStatus(candidate, claimOwner, candidate.ClaimGeneration, status);
            return status;
        }
        catch
        {
            await StoreClaimedStatus(candidate, claimOwner, candidate.ClaimGeneration,
                AuxPowCandidateStatus.Unknown);
            throw;
        }
    }

    private async Task<T> WithClaimLeaseAsync<T>(string operationKey, string claimOwner, long claimGeneration,
        Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        operationCts.CancelAfter(operationTimeout);
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(operationCts.Token);
        var leaseLost = 0;
        var heartbeat = MaintainClaimLeaseAsync(operationKey, claimOwner, claimGeneration, heartbeatCts.Token,
            () =>
            {
                Interlocked.Exchange(ref leaseLost, 1);
                operationCts.Cancel();
            });

        try
        {
            var result = await operation(operationCts.Token);
            if(Volatile.Read(ref leaseLost) != 0)
                throw new InvalidOperationException($"AuxPoW claim lease was lost for {operationKey}");
            return result;
        }
        finally
        {
            heartbeatCts.Cancel();
            try
            {
                await heartbeat;
            }
            catch(OperationCanceledException) when(heartbeatCts.IsCancellationRequested)
            {
            }
        }
    }

    private async Task MaintainClaimLeaseAsync(string operationKey, string claimOwner, long claimGeneration,
        CancellationToken ct, Action onLeaseLost)
    {
        var interval = TimeSpan.FromTicks(Math.Max(1, ClaimLease.Ticks / 3));
        while(true)
        {
            await Task.Delay(interval, ct);
            using var con = await cf.OpenConnectionAsync();
            if(!await repository.RenewClaimAsync(con, operationKey, claimOwner, claimGeneration,
                ClaimLease, ct))
            {
                onLeaseLost();
                return;
            }
        }
    }

    private static void ValidatePayload(AuxPowCandidate candidate, string auxPowHex)
    {
        var parentNetworkId = candidate.ParentNetworkId?.Trim().ToLowerInvariant();
        var parentDaemonId = candidate.ParentDaemonId?.Trim().ToLowerInvariant();
        var networkId = candidate.AuxiliaryNetworkId?.Trim().ToLowerInvariant();
        var daemonId = candidate.AuxiliaryDaemonId?.Trim().ToLowerInvariant();
        var payloadHash = string.IsNullOrEmpty(auxPowHex)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(auxPowHex))).ToLowerInvariant();
        if(string.IsNullOrEmpty(candidate.PoolId) || string.IsNullOrEmpty(candidate.BlockHash) ||
            string.IsNullOrEmpty(candidate.ParentBlockHash) || string.IsNullOrEmpty(candidate.AuxPowPayload) ||
            candidate.AuxPowPayload != auxPowHex || candidate.AuxPowPayloadHash != payloadHash ||
            parentNetworkId?.Length != 64 || parentNetworkId.Any(x => !Uri.IsHexDigit(x)) ||
            candidate.ParentNetworkId != parentNetworkId || parentDaemonId?.Length != 64 ||
            parentDaemonId.Any(x => !Uri.IsHexDigit(x)) || candidate.ParentDaemonId != parentDaemonId ||
            networkId?.Length != 64 || networkId.Any(x => !Uri.IsHexDigit(x)) ||
            candidate.AuxiliaryNetworkId != networkId || daemonId?.Length != 64 ||
            daemonId.Any(x => !Uri.IsHexDigit(x)) || candidate.AuxiliaryDaemonId != daemonId)
            throw new InvalidOperationException("AuxPoW candidate payload identity is incomplete or inconsistent");
    }

    private async Task StoreClaimedStatus(AuxPowCandidate candidate, string claimOwner,
        long claimGeneration, AuxPowCandidateStatus status)
    {
        using var con = await cf.OpenConnectionAsync();
        if(!await repository.SetClaimedStatusAsync(con, candidate.OperationKey, claimOwner, claimGeneration, status,
            CancellationToken.None))
            throw new InvalidOperationException(
                $"AuxPoW candidate {candidate.BlockHash} claimed status transition to {status} was not persisted");
    }
}
