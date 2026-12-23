using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Microsoft.Extensions.Hosting;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace Miningcore.Blockchain.Bitcoin;

/// <summary>
/// Settles accepted Fractal AuxPoW coinbase rewards to the immutable FB address captured at
/// worker authorization. Accounting is isolated from the parent pool by a synthetic pool id.
/// </summary>
public sealed class FbPayoutProcessor : BackgroundService
{
    public FbPayoutProcessor(ClusterConfig clusterConfig, IConnectionFactory cf,
        IBalanceRepository balanceRepo, IPaymentRepository paymentRepo,
        IPayoutOutboxRepository outboxRepository, IMasterClock clock,
        FbRuntimeActivationState fbRuntimeActivation)
    {
        this.clusterConfig = clusterConfig;
        this.cf = cf;
        this.balanceRepo = balanceRepo;
        this.paymentRepo = paymentRepo;
        this.outboxRepository = outboxRepository;
        this.clock = clock;
        this.fbRuntimeActivation = fbRuntimeActivation;
        outbox = new PayoutOutboxCoordinator(cf, outboxRepository);
    }

    private sealed class CandidateRow
    {
        public string PoolId { get; init; }
        public string BlockHash { get; init; }
        public long CoinbaseValue { get; init; }
        public string RewardSnapshot { get; init; }
        public DateTime Created { get; init; }
    }

    private sealed record FbContext(PoolConfig Pool, AuxPowConfig Aux, FbFirstPayoutConfig Config,
        BitcoinPoolPaymentProcessingConfigExtra PaymentConfig, string AccountingPoolId);

    private readonly ClusterConfig clusterConfig;
    private readonly IConnectionFactory cf;
    private readonly IBalanceRepository balanceRepo;
    private readonly IPaymentRepository paymentRepo;
    private readonly IPayoutOutboxRepository outboxRepository;
    private readonly PayoutOutboxCoordinator outbox;
    private readonly IMasterClock clock;
    private readonly FbRuntimeActivationState fbRuntimeActivation;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(4) };
    private readonly ILogger logger = LogManager.GetCurrentClassLogger();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.Info("FB AuxPoW payout processor online");

        while(!ct.IsCancellationRequested)
        {
            // Rebuild this inexpensive configuration view on every cycle. Admin API
            // enable/disable mutations must affect FB payouts without a process restart.
            var contexts = CreateContexts();

            foreach(var context in contexts)
            {
                if(!FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool))
                    continue;

                try
                {
                    Validate(context);
                    if(!context.Pool.PaymentProcessing.TryCaptureExecutionGeneration(out var paymentGeneration))
                        continue;
                    await ProcessContextAsync(context, paymentGeneration, ct);
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested)
                {
                    return;
                }
                catch(Exception ex)
                {
                    logger.Error(ex, $"FB payout processing failed for pool {context.Pool.Id}; payouts remain fail-closed");
                }
            }

            var delay = contexts.Length == 0
                ? 15
                : contexts.Min(x => Math.Max(15, x.Config.SettlementIntervalSeconds));
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
    }

    private FbContext[] CreateContexts() => clusterConfig.Pools
            .Where(x => x.Enabled)
            .Select(CreateContext)
            .Where(x => x != null)
            .ToArray();

    private FbContext CreateContext(PoolConfig pool)
    {
        if(pool.PaymentProcessing == null)
            return null;

        // Startup resolves and validates every enabled pool before hosted services start.
        // Keep this independent allowlist here so a future startup-order regression cannot
        // route native Equihash or another Bitcoin-shaped family into the FB wallet.
        if(!BitcoinPaymentProcessingSafety.SupportsFbPayoutProcessor(pool.Template))
            return null;

        var aux = pool.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()?.AuxPow;
        if(aux?.Enabled != true || aux.FbFirstPayouts == null ||
            (aux.FbFirstPayouts.Enabled != true && !fbRuntimeActivation.IsEnabled(pool.Id)))
            return null;

        var payment = pool.PaymentProcessing.Extra
            .SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>() ?? new();
        return new(pool, aux, aux.FbFirstPayouts, payment, $"{pool.Id}:fb");
    }

    private static void Validate(FbContext context)
    {
        if(context.Pool.PaymentProcessing.PayoutScheme != PayoutScheme.SOLO)
            throw new InvalidOperationException($"Pool {context.Pool.Id}: FB finder-snapshot payouts require SOLO payout scheme");
        if(string.IsNullOrWhiteSpace(context.Aux.RpcUrl) ||
            string.IsNullOrWhiteSpace(context.Aux.RpcUser) ||
            string.IsNullOrWhiteSpace(context.Aux.RpcPassword) ||
            string.IsNullOrWhiteSpace(context.Aux.RewardAddress))
            throw new InvalidOperationException($"Pool {context.Pool.Id}: FB payout routing requires a complete AuxPoW RPC configuration");
        if(!context.PaymentConfig.PayoutOutboxEnabled)
            throw new InvalidOperationException($"Pool {context.Pool.Id}: FB payout routing requires payoutOutboxEnabled");
        if(context.PaymentConfig.PayoutIntervalDays < 0)
            throw new InvalidOperationException("FB payoutIntervalDays must not be negative");
        if(context.Config.MinimumConfirmations < 1)
            throw new InvalidOperationException("FB minimum confirmations must be positive");
        if(context.Config.PaymentConfirmations < 1)
            throw new InvalidOperationException("FB payment confirmations must be positive");
        if(context.Config.MinimumPayout <= 0)
            throw new InvalidOperationException("FB minimum payout must be positive");
        if(context.Config.MinimumPayout != FbPayoutPolicy.MinimumPayout)
            throw new InvalidOperationException("FB minimum payout must be exactly 1 FB");
        if(context.Config.PoolFeePercent is < 0m or >= 100m)
            throw new InvalidOperationException("FB poolFeePercent must be between 0 and 100");
        if(!context.Config.MinersPayTxFees)
            throw new InvalidOperationException("FB payouts currently require minersPayTxFees to preserve reward accounting");
    }

    private async Task ProcessContextAsync(FbContext context, long paymentGeneration, CancellationToken ct)
    {
        if(!FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool))
            return;

        await CreditMatureCandidatesAsync(context, paymentGeneration, ct);

        if(!FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool))
            return;

        await ReconcileOrBroadcastAsync(context, paymentGeneration, ct);
    }

    private async Task CreditMatureCandidatesAsync(FbContext context, long paymentGeneration, CancellationToken ct)
    {
        CandidateRow[] rows;
        using(var con = await cf.OpenConnectionAsync())
        {
            const string sql = @"SELECT poolid, blockhash, coinbasevalue AS CoinbaseValue,
                    rewardsnapshot::text AS RewardSnapshot, created AS Created
                FROM auxpow_candidates
                WHERE poolid = @poolId AND status = 'accepted'
                    AND NULLIF(BTRIM(rewardsnapshot ->> 'FbAddress'), '') IS NOT NULL
                ORDER BY created";
            rows = (await con.QueryAsync<CandidateRow>(new CommandDefinition(sql,
                new { poolId = context.Pool.Id }, cancellationToken: ct))).ToArray();
        }

        foreach(var row in rows)
        {
            if(!FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool))
                return;

            var snapshot = JsonConvert.DeserializeObject<RewardSnapshot>(row.RewardSnapshot);
            if(!FbPayoutPolicy.IsEligible(snapshot))
                continue;

            var tag = $"fb-candidate:{row.BlockHash}";
            bool credited;
            using(var con = await cf.OpenConnectionAsync())
                credited = await balanceRepo.GetBalanceChangeCountByTagAsync(con, null,
                    context.AccountingPoolId, tag) > 0;
            if(credited)
                continue;

            var block = await RpcAsync<JObject>(context, "getblock", [row.BlockHash, 1], ct);
            var confirmations = block.Value<int?>("confirmations") ?? 0;
            if(confirmations < context.Config.MinimumConfirmations)
                continue;

            var coinbaseTxId = block["tx"]?.First?.Value<string>();
            if(string.IsNullOrWhiteSpace(coinbaseTxId))
                throw new InvalidOperationException($"FB block {row.BlockHash} has no coinbase transaction");

            var transaction = await RpcAsync<Transaction>(context, "gettransaction", [coinbaseTxId], ct);
            var category = transaction?.Details?.FirstOrDefault()?.Category;
            if(!string.Equals(category, "generate", StringComparison.Ordinal))
            {
                if(!string.Equals(category, "immature", StringComparison.Ordinal))
                    logger.Warn($"FB candidate {row.BlockHash} is not payable (wallet category {category ?? "missing"})");
                continue;
            }

            if(!FbPayoutPolicy.MatchesWalletReward(row.CoinbaseValue, transaction.Amount))
                throw new InvalidOperationException($"FB candidate {row.BlockHash} reward does not match its wallet coinbase transaction");

            // pool fee by FB block discovery time; the fee part simply stays in the pool's FB wallet
            var feePercent = PoolFeeSchedule.FbFeePercent(context.Config, row.Created);
            var amount = feePercent == 0m
                ? FbPayoutPolicy.ToCoins(row.CoinbaseValue)
                : PoolFeeSchedule.FbNetCoins(row.CoinbaseValue, feePercent);
            if(amount <= 0m)
                continue;
            if(!context.Pool.Enabled ||
                !context.Pool.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var creditLease))
                return;

            using(creditLease)
            {
                await cf.RunTx(async (con, tx) =>
                {
                    await con.ExecuteAsync(new CommandDefinition(
                        "SELECT pg_advisory_xact_lock(hashtextextended(@tag, 0))",
                        new { tag }, tx, cancellationToken: ct));
                    if(await balanceRepo.GetBalanceChangeCountByTagAsync(con, tx,
                        context.AccountingPoolId, tag) == 0)
                        await balanceRepo.AddAmountAsync(con, tx, context.AccountingPoolId,
                            snapshot.FbAddress, amount, "FB AuxPoW block reward", tag, $"fb-block:{row.BlockHash}");
                }, isolation: System.Data.IsolationLevel.Serializable);
            }

            logger.Info($"Credited {amount.ToString("G29", CultureInfo.InvariantCulture)} FB from {row.BlockHash} to durable miner accounting" +
                (feePercent > 0m ? $" ({feePercent.ToString("G29", CultureInfo.InvariantCulture)}% pool fee kept)" : string.Empty));
        }
    }

    private async Task ReconcileOrBroadcastAsync(FbContext context, long paymentGeneration, CancellationToken ct)
    {
        if(!FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool))
            return;
        if(!context.Pool.PaymentProcessing.TryGetExecutionGenerationId(paymentGeneration,
            out var paymentGenerationId))
            return;

        PayoutOutboxRecord open;
        using(var con = await cf.OpenConnectionAsync())
            open = await outboxRepository.GetOpenAsync(con, context.AccountingPoolId, ct);

        if(open != null)
        {
            if(open.Status == PayoutOutboxStatus.Broadcast)
            {
                var tx = await RpcAsync<Transaction>(context, "gettransaction", [open.TransactionId], ct);
                if((tx?.Confirmations ?? 0) >= context.Config.PaymentConfirmations)
                {
                    if(!context.Pool.Enabled ||
                        !context.Pool.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var completionLease))
                        return;

                    using(completionLease)
                        await CompleteAsync(context, open, ct);
                }
                return;
            }

            if(open.Status is PayoutOutboxStatus.Broadcasting or PayoutOutboxStatus.Unknown or
                PayoutOutboxStatus.Failed or PayoutOutboxStatus.IdentityMismatch)
            {
                logger.Error($"FB payout batch {open.BatchKey} requires manual reconciliation ({open.Status}); no resend attempted");
                return;
            }
        }

        if(context.PaymentConfig.PayoutIntervalDays > 0)
        {
            DateTime? lastCompleted;
            using(var con = await cf.OpenConnectionAsync())
                lastCompleted = await outboxRepository.GetLastCompletedAsync(con,
                    context.AccountingPoolId, ct);
            if(!PayoutSchedule.IsDue(clock.Now, lastCompleted,
                context.PaymentConfig.PayoutIntervalDays))
                return;
        }

        Balance[] balances;
        using(var con = await cf.OpenConnectionAsync())
            balances = await balanceRepo.GetPoolBalancesOverThresholdAsync(con,
                context.AccountingPoolId, context.Config.MinimumPayout);

        if(open == null && balances.Length == 0)
            return;

        if(!context.Pool.Enabled ||
            !context.Pool.PaymentProcessing.TryAcquireExecutionLease(paymentGeneration, out var broadcastLease))
            return;

        // The lease authorizes and bounds the complete identity-and-broadcast attempt.
        // Disable publishes false, waits for this attempt to finish, and prevents all later effects.
        using(broadcastLease)
        using(var operationBudget = outbox.CreateOperationBudget(ct))
        {
            var sideEffectIdentity = await ProbePayoutSideEffectIdentityAsync(context, operationBudget.Token);
            var outputs = (open?.Status == PayoutOutboxStatus.Prepared ? open.Outputs :
                balances.Select(x => new PayoutOutboxOutput(x.Address, x.Amount))).ToArray();
            var reservations = open?.Status == PayoutOutboxStatus.Prepared
                ? PayoutOutboxRecoveryPolicy.CreateReservations(open, balances, open.Updated)
                : PayoutOutboxRecoveryPolicy.CreateReservations(outputs, balances, clock.Now);
            var intent = CreateOutboxIntent(open, context.AccountingPoolId, context.Aux.Coin ?? "FB",
                "fb-balances:" + string.Join('|', balances.OrderBy(x => x.Address)
                    .Select(x => $"{x.Address}:{x.Amount.ToString("G29", CultureInfo.InvariantCulture)}:{x.Updated.Ticks}")),
                outputs, sideEffectIdentity, reservations, paymentGenerationId, clock.Now);

            await outbox.BroadcastAsync(intent, reservations, async token =>
                await ProbePayoutSideEffectIdentityAsync(context, token), async token =>
            {
                var amounts = intent.Outputs.ToDictionary(x => x.Address, x => x.Amount);
                var subtractFeesFrom = amounts.Keys.ToArray();
                return await RpcAsync<string>(context, "sendmany",
                    [string.Empty, amounts, 1,
                        intent.GetCorrelationComment("Miningcore FB AuxPoW payout"), subtractFeesFrom], token);
            }, operationBudget);
        }
    }

    internal static PayoutOutboxIntent CreateOutboxIntent(PayoutOutboxRecord open, string poolId,
        string coin, string sourceKey, IReadOnlyList<PayoutOutboxOutput> outputs,
        PayoutSideEffectIdentity sideEffectIdentity,
        IReadOnlyList<PayoutBalanceReservation> reservations, string paymentGeneration, DateTime now)
    {
        if(open == null)
            return PayoutOutboxIntent.Create(poolId, coin, sourceKey, outputs,
                sideEffectIdentity, reservations, paymentGeneration, now);

        if(open.Status != PayoutOutboxStatus.Prepared)
            throw new InvalidOperationException(
                $"Only a prepared FB payout outbox may be resumed, not {open.Status}");

        return new PayoutOutboxIntent
            {
                BatchKey = open.BatchKey,
                SourceKey = open.SourceKey,
                PoolId = open.PoolId,
                Coin = open.Coin,
                Outputs = open.Outputs,
                Reservations = open.Reservations,
                PaymentGeneration = open.PaymentGeneration,
                SideEffectIdentity = open.SideEffectIdentity,
                Created = open.Created,
                Updated = open.Updated,
            };
    }

    private async Task CompleteAsync(FbContext context, PayoutOutboxRecord batch, CancellationToken ct)
    {
        await cf.RunTx(async (con, tx) =>
        {
            foreach(var output in batch.Outputs)
            {
                await balanceRepo.AddAmountAsync(con, tx, context.AccountingPoolId, output.Address,
                    -output.Amount, "FB payout", $"fb-payout:{batch.BatchKey}");
                await paymentRepo.InsertAsync(con, tx, new Payment
                {
                    PoolId = context.AccountingPoolId,
                    Coin = context.Aux.Coin ?? "FB",
                    Address = output.Address,
                    Amount = output.Amount,
                    TransactionConfirmationData = batch.TransactionId,
                    Created = clock.Now,
                });
            }

            await outboxRepository.MarkCompletedAsync(con, tx, batch.BatchKey,
                batch.TransactionId, ct);
        }, isolation: System.Data.IsolationLevel.Serializable);

        logger.Info($"Completed and reconciled FB payout {batch.TransactionId}");
    }

    private async Task<T> RpcAsync<T>(FbContext context, string method, object[] parameters, CancellationToken ct)
    {
        var payload = JsonConvert.SerializeObject(new
        {
            jsonrpc = "1.0",
            id = $"miningcore-{context.Pool.Id}-fb-payout",
            method,
            @params = parameters,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, context.Aux.RpcUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(
            $"{context.Aux.RpcUser}:{context.Aux.RpcPassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        var json = JObject.Parse(body);
        var error = json["error"];
        if(error != null && error.Type != JTokenType.Null)
            throw new InvalidOperationException($"FB RPC {method} failed: {error.Value<int?>("code")} {error.Value<string>("message")}");
        return json["result"]!.ToObject<T>();
    }

    private async Task<PayoutSideEffectIdentity> ProbePayoutSideEffectIdentityAsync(FbContext context,
        CancellationToken ct)
    {
        var network = await RpcAsync<string>(context, "getblockhash", [0], ct);
        var address = await RpcAsync<AddressInfo>(context, "getaddressinfo", [context.Aux.RewardAddress], ct);
        var wallet = await RpcAsync<BitcoinWalletInfo>(context, "getwalletinfo", [], ct);
        return PayoutSideEffectIdentityPolicy.Create(network,
            PayoutSideEffectIdentityPolicy.CreateDaemonId(context.Aux.RpcUrl), context.Aux.RewardAddress,
            address, wallet);
    }
}
