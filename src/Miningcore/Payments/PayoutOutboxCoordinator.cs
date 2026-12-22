using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using System.Security.Cryptography;

namespace Miningcore.Payments;

public sealed record PayoutBroadcastResult(PayoutOutboxStatus Status, string TransactionId);

public sealed class PayoutOutboxOperationBudget : IDisposable
{
    internal PayoutOutboxOperationBudget(CancellationToken parent, TimeSpan timeout)
    {
        Source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        Source.CancelAfter(timeout);
    }

    internal CancellationTokenSource Source { get; }
    public CancellationToken Token => Source.Token;
    public void Dispose() => Source.Dispose();
}

public sealed class PayoutOutboxCoordinator
{
    // FB permits a single daemon request to run for four minutes. Bound the
    // complete post-claim chain independently and leave a database-finalization
    // margin inside the database-clock lease.
    private static readonly TimeSpan DefaultBroadcastOperationBudget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultBroadcastClaimLease = TimeSpan.FromMinutes(15);
    public PayoutOutboxCoordinator(IConnectionFactory cf, IPayoutOutboxRepository repository)
        : this(cf, repository, DefaultBroadcastOperationBudget, DefaultBroadcastClaimLease)
    {
    }

    internal PayoutOutboxCoordinator(IConnectionFactory cf, IPayoutOutboxRepository repository,
        TimeSpan broadcastOperationBudget, TimeSpan broadcastClaimLease)
    {
        if(broadcastOperationBudget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(broadcastOperationBudget));
        if(broadcastClaimLease <= broadcastOperationBudget)
            throw new ArgumentException("Broadcast claim lease must exceed the complete RPC-chain budget",
                nameof(broadcastClaimLease));
        this.cf = cf;
        this.repository = repository;
        this.broadcastOperationBudget = broadcastOperationBudget;
        this.broadcastClaimLease = broadcastClaimLease;
    }

    private readonly IConnectionFactory cf;
    private readonly IPayoutOutboxRepository repository;
    private readonly TimeSpan broadcastOperationBudget;
    private readonly TimeSpan broadcastClaimLease;

    public PayoutOutboxOperationBudget CreateOperationBudget(CancellationToken ct) =>
        new(ct, broadcastOperationBudget);

    public async Task<PayoutBroadcastResult> BroadcastAsync(PayoutOutboxIntent intent,
        IReadOnlyList<PayoutBalanceReservation> reservations,
        Func<CancellationToken, Task<PayoutSideEffectIdentity>> probeIdentity,
        Func<CancellationToken, Task<string>> broadcast,
        CancellationToken ct)
    {
        using var budget = CreateOperationBudget(ct);
        return await BroadcastAsync(intent, reservations, probeIdentity, broadcast, budget);
    }

    public async Task<PayoutBroadcastResult> BroadcastAsync(PayoutOutboxIntent intent,
        IReadOnlyList<PayoutBalanceReservation> reservations,
        Func<CancellationToken, Task<PayoutSideEffectIdentity>> probeIdentity,
        Func<CancellationToken, Task<string>> broadcast,
        PayoutOutboxOperationBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var operationToken = budget.Token;

        PayoutOutboxPrepareResult prepared;
        using(var con = await cf.OpenConnectionAsync())
            prepared = await repository.PrepareAsync(con, intent, reservations, operationToken);

        if(prepared == PayoutOutboxPrepareResult.Conflict)
            throw new InvalidOperationException($"Conflicting payout outbox batch {intent.BatchKey}");

        if(prepared != PayoutOutboxPrepareResult.Inserted &&
            prepared != PayoutOutboxPrepareResult.ExistingPrepared)
            return await ExistingAsync(prepared, intent.BatchKey, operationToken);

        var liveIdentity = PayoutSideEffectIdentity.Normalize(
            await probeIdentity(operationToken).WaitAsync(operationToken));
        if(intent.SideEffectIdentity == null || liveIdentity != intent.SideEffectIdentity)
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.MarkIdentityMismatchAsync(con, intent.BatchKey, CancellationToken.None);
            throw new InvalidOperationException($"Payout outbox {intent.BatchKey} network/daemon/wallet identity changed");
        }

        PayoutBroadcastClaim claim;
        using(var con = await cf.OpenConnectionAsync())
        {
            var claimOwner = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            claim = await repository.TryClaimBroadcastAsync(con, intent.BatchKey, liveIdentity,
                reservations, intent.PaymentGeneration, claimOwner, broadcastClaimLease, operationToken);
            if(claim == null)
            {
                var current = await repository.GetByBatchKeyAsync(con, intent.BatchKey, operationToken) ??
                    throw new InvalidOperationException($"Payout outbox {intent.BatchKey} disappeared before broadcast");
                return ExistingStatus(current);
            }
        }

        PayoutSideEffectIdentity preBroadcastIdentity;
        try
        {
            preBroadcastIdentity = PayoutSideEffectIdentity.Normalize(
                await probeIdentity(operationToken).WaitAsync(operationToken));
        }
        catch
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.ReleaseBroadcastClaimAsync(con, intent.BatchKey, claim, CancellationToken.None);
            throw;
        }

        if(preBroadcastIdentity != intent.SideEffectIdentity)
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.MarkIdentityMismatchAsync(con, intent.BatchKey, claim, CancellationToken.None);
            throw new InvalidOperationException(
                $"Payout outbox {intent.BatchKey} network/daemon/wallet identity changed after broadcast claim");
        }

        try
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.BeginBroadcastAsync(con, intent.BatchKey, claim, operationToken);
        }
        catch
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.ReleaseBroadcastClaimAsync(con, intent.BatchKey, claim, CancellationToken.None);
            throw;
        }

        string transactionId;
        try
        {
            transactionId = NormalizeTransactionId(await broadcast(operationToken).WaitAsync(operationToken));
            using(var con = await cf.OpenConnectionAsync())
                await repository.CheckpointBroadcastCandidateAsync(con, intent.BatchKey, transactionId, claim,
                    CancellationToken.None);
            var postBroadcastIdentity = PayoutSideEffectIdentity.Normalize(
                await probeIdentity(operationToken).WaitAsync(operationToken));
            if(postBroadcastIdentity != intent.SideEffectIdentity)
                throw new InvalidOperationException(
                    $"Payout outbox {intent.BatchKey} network/daemon/wallet identity changed during broadcast");
        }
        catch
        {
            using var con = await cf.OpenConnectionAsync();
            await repository.MarkUnknownAsync(con, intent.BatchKey, claim, CancellationToken.None);
            throw;
        }

        using(var con = await cf.OpenConnectionAsync())
            await repository.MarkBroadcastAsync(con, intent.BatchKey, transactionId, claim,
                CancellationToken.None);

        return new(PayoutOutboxStatus.Broadcast, transactionId);
    }


    private async Task<PayoutBroadcastResult> ExistingAsync(PayoutOutboxPrepareResult result,
        string batchKey, CancellationToken ct)
    {
        string transactionId = null;
        if(result is PayoutOutboxPrepareResult.ExistingBroadcast or
            PayoutOutboxPrepareResult.ExistingCompleted)
        {
            using var con = await cf.OpenConnectionAsync();
            transactionId = NormalizeTransactionId(await repository.GetTransactionIdAsync(con, batchKey, ct));
        }

        return result switch
        {
            PayoutOutboxPrepareResult.ExistingBroadcasting => new(PayoutOutboxStatus.Broadcasting, null),
            PayoutOutboxPrepareResult.ExistingBroadcast => new(PayoutOutboxStatus.Broadcast, transactionId),
            PayoutOutboxPrepareResult.ExistingCompleted => new(PayoutOutboxStatus.Completed, transactionId),
            PayoutOutboxPrepareResult.ExistingUnknown => new(PayoutOutboxStatus.Unknown, null),
            PayoutOutboxPrepareResult.ExistingFailed => new(PayoutOutboxStatus.Failed, null),
            PayoutOutboxPrepareResult.ExistingIdentityMismatch =>
                new(PayoutOutboxStatus.IdentityMismatch, null),
            _ => throw new InvalidOperationException($"Unexpected payout outbox state {result}"),
        };
    }

    private static PayoutBroadcastResult ExistingStatus(PayoutOutboxRecord current)
    {
        return current.Status switch
        {
            PayoutOutboxStatus.Prepared => new(current.Status, null),
            PayoutOutboxStatus.Broadcasting => new(current.Status, null),
            PayoutOutboxStatus.Broadcast => new(current.Status, NormalizeTransactionId(current.TransactionId)),
            PayoutOutboxStatus.Completed => new(current.Status, NormalizeTransactionId(current.TransactionId)),
            PayoutOutboxStatus.Unknown => new(current.Status, null),
            PayoutOutboxStatus.Failed => new(current.Status, null),
            PayoutOutboxStatus.IdentityMismatch => new(current.Status, null),
            _ => throw new InvalidOperationException(
                $"Unexpected payout outbox state {current.Status} after broadcast claim failure"),
        };
    }

    private static string NormalizeTransactionId(string transactionId)
    {
        if(transactionId?.Length != 64 ||
            transactionId.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException(
                "Payout RPC transaction id must match the canonical lowercase 64-hex format");
        return transactionId;
    }
}
