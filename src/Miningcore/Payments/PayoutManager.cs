using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Autofac;
using Autofac.Features.Metadata;
using Dapper;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using NLog;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments;

/// <summary>
/// Coin agnostic payment processor
/// </summary>
public class PayoutManager : BackgroundService
{
    public PayoutManager(IComponentContext ctx,
        IConnectionFactory cf,
        IBlockRepository blockRepo,
        IShareRepository shareRepo,
        IBalanceRepository balanceRepo,
        ClusterConfig clusterConfig,
        IMessageBus messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(messageBus);

        this.ctx = ctx;
        this.cf = cf;
        this.blockRepo = blockRepo;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.messageBus = messageBus;
        this.clusterConfig = clusterConfig;

        interval = TimeSpan.FromSeconds(clusterConfig.PaymentProcessing.Interval > 0 ?
            clusterConfig.PaymentProcessing.Interval : 600);
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IComponentContext ctx;
    private readonly IShareRepository shareRepo;
    private readonly IMessageBus messageBus;
    private readonly TimeSpan interval;
    private readonly ConcurrentDictionary<string, IMiningPool> pools = new();
    private readonly ClusterConfig clusterConfig;
    private readonly CompositeDisposable disposables = new();

#if !DEBUG
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromSeconds(15);
#endif

    internal void AttachPool(IMiningPool pool)
    {
        pools.TryAdd(pool.Config.Id, pool);
    }

    private void OnPoolStatusNotification(PoolStatusNotification notification)
    {
        if(notification.Status == PoolStatus.Online)
            AttachPool(notification.Pool);
    }

    internal async Task<(bool Completed, string[] ObservedPoolIds)> ProcessPoolsAsync(CancellationToken ct)
    {
        var expectedPoolIds = GetEnabledPoolIds();
        var poolSnapshot = pools.Values.ToArray();
        var observedPoolIds = new List<string>();
        var completed = true;

        foreach(var pool in poolSnapshot)
        {
            var poolConfig = pool.Config;
            var poolId = poolConfig?.Id ?? "(unknown)";

            try
            {
                if(poolConfig?.Enabled != true)
                    continue;

                if(poolConfig.PaymentProcessing == null)
                {
                    completed = false;
                    continue;
                }

                if(poolConfig.PaymentProcessing.Enabled != true)
                {
                    observedPoolIds.Add(poolConfig.Id);
                    continue;
                }

                if(!poolConfig.PaymentProcessing.TryCaptureExecutionGeneration(out var paymentGeneration))
                {
                    completed = false;
                    continue;
                }

                logger.Info(() => $"Processing payments for pool {poolId}");

                // Runtime configuration is mutable through the Admin API. Independently
                // fail closed at the durable side-effect boundary even if another caller
                // bypasses the controller's enable-time validation. Resolve the handler
                // family once, then validate and dispatch that immutable decision so a
                // concurrent template mutation cannot switch to a legacy payout handler.
                var family = BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(poolConfig.Template);
                BitcoinPaymentProcessingSafety.ValidateEnabled(poolConfig, family);

                // resolve payout handler
                var handlerImpl = ctx.Resolve<IEnumerable<Meta<Lazy<IPayoutHandler, CoinFamilyAttribute>>>>()
                    .First(x => x.Value.Metadata.SupportedFamilies.Contains(family)).Value;

                var handler = handlerImpl.Value;
                await handler.ConfigureAsync(clusterConfig, poolConfig, ct);

                // resolve payout scheme
                var scheme = ctx.ResolveKeyed<IPayoutScheme>(poolConfig.PaymentProcessing.PayoutScheme);

                if(poolConfig.PaymentProcessing?.Enabled != true)
                {
                    completed = false;
                    continue;
                }

                await UpdatePoolBalancesAsync(pool, poolConfig, handler, scheme, paymentGeneration, ct);

                if(poolConfig.PaymentProcessing?.Enabled != true)
                {
                    completed = false;
                    continue;
                }

                await PayoutPoolBalancesAsync(pool, poolConfig, handler, paymentGeneration, ct);

                if(!poolConfig.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var completionLease))
                {
                    completed = false;
                    continue;
                }

                using(completionLease)
                    observedPoolIds.Add(poolConfig.Id);
            }

            catch(InvalidOperationException ex)
            {
                completed = false;
                logger.Error(ex.InnerException ?? ex, () => $"[{poolId}] Payment processing failed");
            }

            catch(AggregateException ex)
            {
                completed = false;
                switch(ex.InnerException)
                {
                    case HttpRequestException httpEx:
                        logger.Error(() => $"[{poolId}] Payment processing failed: {httpEx.Message}");
                        break;

                    default:
                        logger.Error(ex.InnerException, () => $"[{poolId}] Payment processing failed");
                        break;
                }
            }

            catch(Exception ex)
            {
                completed = false;
                logger.Error(ex, () => $"[{poolId}] Payment processing failed");
            }
        }

        var observed = observedPoolIds
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var currentExpectedPoolIds = GetEnabledPoolIds();

        // Pool instances are attached only after reaching Online. Never publish a
        // completed worker cycle unless every configured enabled pool participated.
        // Re-reading the configured set also fences concurrent enable/disable changes.
        completed = completed &&
            expectedPoolIds.SequenceEqual(currentExpectedPoolIds, StringComparer.Ordinal) &&
            expectedPoolIds.SequenceEqual(observed, StringComparer.Ordinal);

        return (completed, observed);
    }

    private string[] GetEnabledPoolIds() => (clusterConfig.Pools ?? [])
        .Where(x => x?.Enabled == true && !string.IsNullOrWhiteSpace(x.Id))
        .Select(x => x.Id)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(x => x, StringComparer.Ordinal)
        .ToArray();

    private async Task<long> StartPayoutCycleAsync(CancellationToken ct)
    {
        const string query = @"UPDATE payout_worker_cycles
            SET cycleid = cycleid + 1, started = now(), completed = NULL, observedpoolids = NULL
            WHERE singleton = 1
            RETURNING cycleid";
        var cycleId = await cf.Run(con => con.ExecuteScalarAsync<long>(
            new CommandDefinition(query, cancellationToken: ct)));
        if(cycleId <= 0)
            throw new InvalidOperationException("Could not durably start payout worker cycle");
        return cycleId;
    }

    private async Task CompletePayoutCycleAsync(long cycleId, string[] observedPoolIds, CancellationToken ct)
    {
        const string query = @"UPDATE payout_worker_cycles
            SET completed = now(), observedpoolids = @observedPoolIds
            WHERE singleton = 1 AND cycleid = @cycleId AND completed IS NULL";
        var changed = await cf.Run(con => con.ExecuteAsync(
            new CommandDefinition(query, new { cycleId, observedPoolIds }, cancellationToken: ct)));
        if(changed != 1)
            throw new InvalidOperationException("Could not durably complete payout worker cycle");
    }

    private async Task UpdatePoolBalancesAsync(IMiningPool pool, PoolConfig poolConfig, IPayoutHandler handler,
        IPayoutScheme scheme, long paymentGeneration, CancellationToken ct)
    {
        // get pending blockRepo for pool
        var pendingBlocks = await cf.Run(con => blockRepo.GetPendingBlocksForPoolAsync(con, poolConfig.Id));

        // classify
        var updatedBlocks = await handler.ClassifyBlocksAsync(pool, pendingBlocks, ct);

        if(updatedBlocks.Any())
        {
            foreach(var block in updatedBlocks.OrderBy(x => x.Created))
            {
                if(poolConfig.PaymentProcessing?.Enabled != true)
                    return;

                if(!poolConfig.Enabled ||
                    !poolConfig.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var lease))
                    return;

                logger.Info(() => $"Processing payments for pool {poolConfig.Id}, block {block.BlockHeight}");

                using(lease)
                {
                    await cf.RunTx(async (con, tx) =>
                    {
                        if(!block.Effort.HasValue)  // fill block effort if empty
                            await CalculateBlockEffortAsync(pool, poolConfig, block, handler, ct);

                        if(!block.MinerEffort.HasValue)  // fill block miner effort if empty
                            await CalculateMinerEffortAsync(pool, poolConfig, block, handler, ct);

                        switch(block.Status)
                        {
                            case BlockStatus.Confirmed:
                                // blockchains that do not support block-reward payments via coinbase Tx
                                // must generate balance records for all reward recipients instead
                                var blockReward = await handler.UpdateBlockRewardBalancesAsync(con, tx, pool, block, ct);

                                await scheme.UpdateBalancesAsync(con, tx, pool, handler, block, blockReward, ct);
                                await blockRepo.UpdateBlockAsync(con, tx, block);
                                break;

                            case BlockStatus.Orphaned:
                            case BlockStatus.Pending:
                                await blockRepo.UpdateBlockAsync(con, tx, block);
                                break;
                        }
                    });
                }
            }
        }

        else
            logger.Info(() => $"No updated blocks for pool {poolConfig.Id}");
    }

    private async Task PayoutPoolBalancesAsync(IMiningPool pool, PoolConfig config, IPayoutHandler handler,
        long paymentGeneration, CancellationToken ct)
    {
        var poolBalancesOverMinimum = await cf.Run(con =>
            balanceRepo.GetPoolBalancesOverThresholdAsync(con, config.Id, config.PaymentProcessing.MinimumPayment));

        if(poolBalancesOverMinimum.Length > 0)
        {
            try
            {
                // Entering PayoutAsync authorizes one durable outbox attempt. A
                // concurrent disable drains that already-authorized attempt but
                // the outer boundary prevents every later payout.
                if(config.PaymentProcessing?.Enabled != true)
                    return;

                if(!config.Enabled ||
                    !config.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var lease))
                    return;

                using(lease)
                    await handler.PayoutAsync(pool, poolBalancesOverMinimum, ct);
            }

            catch(Exception ex)
            {
                await NotifyPayoutFailureAsync(poolBalancesOverMinimum, config, ex);
                throw;
            }
        }

        else
            logger.Info(() => $"No balances over configured minimum payout for pool {config.Id}");
    }

    private Task NotifyPayoutFailureAsync(Balance[] balances, PoolConfig pool, Exception ex)
    {
        messageBus.SendMessage(new PaymentNotification(pool.Id, ex.Message, balances.Sum(x => x.Amount), pool.Template.Symbol));

        return Task.CompletedTask;
    }

    private async Task CalculateBlockEffortAsync(IMiningPool pool, PoolConfig poolConfig, Block block, IPayoutHandler handler, CancellationToken ct)
    {
        // get share date-range
        var from = DateTime.MinValue;
        var to = block.Created;

        // get last block for pool
        var lastBlock = await cf.Run(con => blockRepo.GetBlockBeforeAsync(con, poolConfig.Id, new[]
        {
            BlockStatus.Confirmed,
            BlockStatus.Orphaned,
            BlockStatus.Pending,
        }, block.Created));

        if(lastBlock != null)
            from = lastBlock.Created;

        block.Effort = await cf.Run(con =>
            shareRepo.GetEffectiveAccumulatedShareDifficultyBetweenAsync(con, pool.Config.Id, from, to, ct));

        if(block.Effort.HasValue)
            block.Effort = handler.AdjustBlockEffort(block.Effort.Value);
    }

    private async Task CalculateMinerEffortAsync(IMiningPool pool, PoolConfig poolConfig, Block block, IPayoutHandler handler, CancellationToken ct)
    {
        // get share date-range
        var from = DateTime.MinValue;
        var to = block.Created;

        var miner = block.Miner;

        // get last block for pool even for "MinerEffort". We use the same method as pool effort because adding miner address in the equation will just create an overlap in the final calculationMore actions
        var lastBlock = await cf.Run(con => blockRepo.GetBlockBeforeAsync(con, poolConfig.Id, new[]
        {
            BlockStatus.Confirmed,
            BlockStatus.Orphaned,
            BlockStatus.Pending,
        }, block.Created));

        if(lastBlock != null)
            from = lastBlock.Created;

	block.MinerEffort = await cf.Run(con => shareRepo.GetMinerShareDifficultyBetweenAsync(con, pool.Config.Id, miner, from, to, ct));

        if(block.MinerEffort.HasValue)
            block.MinerEffort = handler.AdjustBlockEffort(block.MinerEffort.Value);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            // monitor pool lifetime
            disposables.Add(messageBus.Listen<PoolStatusNotification>()
                .ObserveOn(TaskPoolScheduler.Default)
                .Subscribe(OnPoolStatusNotification));

            logger.Info(() => "Online");

            // Allow all pools to actually come up before the first payment processing run
            await Task.Delay(initialRunDelay, ct);

            using var timer = new PeriodicTimer(interval);

            do
            {
                try
                {
                    var cycleId = await StartPayoutCycleAsync(ct);
                    var (completed, observedPoolIds) = await ProcessPoolsAsync(ct);
                    if(completed)
                        await CompletePayoutCycleAsync(cycleId, observedPoolIds, ct);
                    else
                        logger.Warn(() => $"Payout cycle {cycleId} remains incomplete because an enabled pool failed");
                }

                catch(OperationCanceledException)
                {
                    // ignored
                }

                catch(Exception ex)
                {
                    logger.Error(ex);
                }
            } while(await timer.WaitForNextTickAsync(ct));

            logger.Info(() => "Offline");
        }

        finally
        {
            disposables.Dispose();
        }
    }
}
