using Autofac;
using AutoMapper;
using Dapper;
using System.Globalization;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Time;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Block = Miningcore.Persistence.Model.Block;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Bitcoin;

[CoinFamily(CoinFamily.Bitcoin, CoinFamily.Nexa)]
public class BitcoinPayoutHandler : PayoutHandlerBase,
    IPayoutHandler
{
    public BitcoinPayoutHandler(
        IComponentContext ctx,
        IConnectionFactory cf,
        IMapper mapper,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        IPayoutOutboxRepository payoutOutboxRepository,
        IMasterClock clock,
        IMessageBus messageBus) :
        base(cf, mapper, shareRepo, blockRepo, balanceRepo, paymentRepo, clock, messageBus)
    {
        Contract.RequiresNonNull(ctx);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);

        this.ctx = ctx;
        this.payoutOutboxRepository = payoutOutboxRepository;
        payoutOutbox = new PayoutOutboxCoordinator(cf, payoutOutboxRepository);
    }

    protected readonly IComponentContext ctx;
    private readonly IPayoutOutboxRepository payoutOutboxRepository;
    private readonly PayoutOutboxCoordinator payoutOutbox;
    protected RpcClient rpcClient;
    protected BitcoinPoolConfigExtra extraPoolConfig;
    protected BitcoinDaemonEndpointConfigExtra extraPoolEndpointConfig;
    protected BitcoinPoolPaymentProcessingConfigExtra extraPoolPaymentProcessingConfig;

    private int payoutDecimalPlaces = 4;
    private CoinTemplate coin;
    private int minConfirmations;

    protected override string LogCategory => "Bitcoin Payout Handler";

    #region IPayoutHandler

    public virtual Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;

        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>();
        extraPoolEndpointConfig = pc.Extra.SafeExtensionDataAs<BitcoinDaemonEndpointConfigExtra>();
        extraPoolPaymentProcessingConfig = pc.PaymentProcessing.Extra.SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>();
        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled != true)
            throw new PoolStartupException(
                $"Pool {pc.Id}: Bitcoin-family payment processing requires payoutOutboxEnabled=true", pc.Id);

        coin = poolConfig.Template.As<CoinTemplate>();
        if(coin is BitcoinTemplate bitcoinTemplate)
        {
            minConfirmations = extraPoolEndpointConfig?.MinimumConfirmations ?? bitcoinTemplate.CoinbaseMinConfimations ?? BitcoinConstants.CoinbaseMinConfimations;
            payoutDecimalPlaces = bitcoinTemplate.PayoutDecimalPlaces ?? 4;
        }
        else
            minConfirmations = extraPoolEndpointConfig?.MinimumConfirmations ?? BitcoinConstants.CoinbaseMinConfimations;

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinPayoutHandler), pc);

        var jsonSerializerSettings = ctx.Resolve<JsonSerializerSettings>();
        rpcClient = new RpcClient(pc.Daemons.First(), jsonSerializerSettings, messageBus, pc.Id);

        return Task.CompletedTask;
    }

    public virtual async Task<Block[]> ClassifyBlocksAsync(IMiningPool pool, Block[] blocks, CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(blocks);

        var pageSize = 100;
        var pageCount = (int) Math.Ceiling(blocks.Length / (double) pageSize);
        var result = new List<Block>();

        for(var i = 0; i < pageCount; i++)
        {
            // get a page full of blocks
            var page = blocks
                .Skip(i * pageSize)
                .Take(pageSize)
                .ToArray();

            // build command batch (block.TransactionConfirmationData is the hash of the blocks coinbase transaction)
            var batch = page.Select(block => new RpcRequest(BitcoinCommands.GetTransaction,
                new[] { block.TransactionConfirmationData })).ToArray();

            // execute batch
            var results = await rpcClient.ExecuteBatchAsync(logger, ct, batch);

            for(var j = 0; j < results.Length; j++)
            {
                var cmdResult = results[j];

                var transactionInfo = cmdResult.Response?.ToObject<Transaction>();
                var block = page[j];

                // check error
                if(cmdResult.Error != null)
                {
                    // Code -5 interpreted as "orphaned"
                    if(cmdResult.Error.Code == -5)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);

                        logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to daemon error {cmdResult.Error.Code}");

                        messageBus.NotifyBlockUnlocked(poolConfig.Id, block, coin);
                    }

                    else
                        logger.Warn(() => $"[{LogCategory}] Daemon reports error '{cmdResult.Error.Message}' (Code {cmdResult.Error.Code}) for transaction {page[j].TransactionConfirmationData}");
                }

                // missing transaction details are indeterminate and must not change financial state
                else if(transactionInfo?.Details == null || transactionInfo.Details.Length == 0)
                {
                    logger.Warn(() => $"[{LogCategory}] Daemon returned no transaction details for block {block.BlockHeight}; leaving block unchanged");
                }

                else
                {
                    switch(transactionInfo.Details[0].Category)
                    {
                        case "orphan":
                            block.Status = BlockStatus.Orphaned;
                            block.ConfirmationProgress = 0;
                            block.Reward = 0;
                            result.Add(block);

                            logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned by wallet transaction state");

                            messageBus.NotifyBlockUnlocked(poolConfig.Id, block, coin);
                            break;

                        case "immature":
                            // update progress
                            block.ConfirmationProgress = Math.Min(1.0d, (double) transactionInfo.Confirmations / minConfirmations);
                            block.Reward = transactionInfo.Amount;  // update actual block-reward from coinbase-tx
                            result.Add(block);

                            messageBus.NotifyBlockConfirmationProgress(poolConfig.Id, block, coin);
                            break;

                        case "generate":
                            // matured and spendable coinbase transaction
                            block.Status = BlockStatus.Confirmed;
                            block.ConfirmationProgress = 1;
                            block.Reward = transactionInfo.Amount;  // update actual block-reward from coinbase-tx
                            result.Add(block);

                            logger.Info(() => $"[{LogCategory}] Unlocked block {block.BlockHeight} worth {FormatAmount(block.Reward)}");

                            messageBus.NotifyBlockUnlocked(poolConfig.Id, block, coin);
                            break;

                        default:
                            logger.Warn(() => $"[{LogCategory}] Daemon returned unknown transaction category '{transactionInfo.Details[0].Category}' for block {block.BlockHeight}; leaving block unchanged");
                            break;
                    }
                }
            }
        }

        return result.ToArray();
    }

    public virtual async Task PayoutAsync(IMiningPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        string paymentGeneration = null;
        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true &&
            !poolConfig.PaymentProcessing.TryCaptureExecutionGeneration(out _, out paymentGeneration))
            return;

        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true)
        {
            using var lockConnection = await cf.OpenConnectionAsync();
            var lockKey = $"miningcore:payout:{poolConfig.Id}";
            await lockConnection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_lock(hashtextextended(@lockKey, 0))", new { lockKey },
                cancellationToken: ct));

            try
            {
                var freshBalances = await balanceRepo.GetPoolBalancesOverThresholdAsync(lockConnection,
                    poolConfig.Id, poolConfig.PaymentProcessing.MinimumPayment);
                await PayoutCoreAsync(pool, freshBalances, paymentGeneration, ct);
            }

            finally
            {
                await lockConnection.ExecuteAsync(new CommandDefinition(
                    "SELECT pg_advisory_unlock(hashtextextended(@lockKey, 0))", new { lockKey },
                    cancellationToken: CancellationToken.None));
            }

            return;
        }

        await PayoutCoreAsync(pool, balances, paymentGeneration, ct);
    }

    private async Task PayoutCoreAsync(IMiningPool pool, Balance[] balances, string paymentGeneration,
        CancellationToken ct)
    {
        PayoutOutboxRecord openBatch = null;

        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true)
        {
            using(var con = await cf.OpenConnectionAsync())
                openBatch = await payoutOutboxRepository.GetOpenAsync(con, poolConfig.Id, ct);

            if(openBatch != null)
            {
                if(ShouldCompleteOpenBatch(openBatch, coin.Symbol))
                {
                    var recoveredBalances = openBatch.Outputs.Select(output =>
                        new Balance
                        {
                            PoolId = poolConfig.Id,
                            Address = output.Address,
                            Amount = output.Amount,
                            Created = openBatch.Created,
                            Updated = openBatch.Updated,
                        }).ToArray();

                    await PersistPaymentsAsync(recoveredBalances, openBatch.TransactionId,
                        (con, tx) => payoutOutboxRepository.MarkCompletedAsync(con, tx, openBatch.BatchKey,
                            openBatch.TransactionId, CancellationToken.None));
                    NotifyPayoutSuccess(poolConfig.Id, recoveredBalances, new[] { openBatch.TransactionId }, null);
                    return;
                }
            }
        }

        // build args. Durable outbox payouts use one canonical recipient order because
        // Bitcoin Core assigns an indivisible fee remainder to the first recipient.
        IEnumerable<Balance> payableBalances = balances.Where(x => x.Amount > 0);
        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true)
            payableBalances = payableBalances.OrderBy(x => x.Address, StringComparer.Ordinal);

        var amounts = openBatch?.Status == PayoutOutboxStatus.Prepared
            ? openBatch.Outputs.ToDictionary(x => x.Address, x => x.Amount, StringComparer.Ordinal)
            : payableBalances.ToDictionary(x => x.Address,
                x => NormalizePayoutAmount(x.Amount, payoutDecimalPlaces));

        if(amounts.Count == 0)
            return;

        var payoutIntervalDays = extraPoolPaymentProcessingConfig?.PayoutIntervalDays ?? 0;
        if(payoutIntervalDays < 0)
            throw new InvalidOperationException("payoutIntervalDays must not be negative");
        if(payoutIntervalDays > 0 && extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled != true)
            throw new InvalidOperationException("payoutIntervalDays requires payoutOutboxEnabled");

        if(payoutIntervalDays > 0)
        {
            DateTime? lastCompleted;
            using(var con = await cf.OpenConnectionAsync())
                lastCompleted = await payoutOutboxRepository.GetLastCompletedAsync(con, poolConfig.Id, ct);

            if(!PayoutSchedule.IsDue(clock.Now, lastCompleted, payoutIntervalDays))
            {
                logger.Info(() => $"[{LogCategory}] Weekly payout for {poolConfig.Id} is not due yet");
                return;
            }
        }

        logger.Info(() => $"[{LogCategory}] Paying {FormatAmount(balances.Sum(x => x.Amount))} to {balances.Length} addresses");

        object[] args;

        var identifier = !string.IsNullOrEmpty(clusterConfig.PaymentProcessing?.CoinbaseString) ?
            clusterConfig.PaymentProcessing.CoinbaseString.Trim() : "Miningcore";

        var comment = $"{identifier} Payment";

        var brokenSendMany = extraPoolConfig?.HasBrokenSendMany == true ||
            poolConfig.Template is BitcoinTemplate { HasBrokenSendMany: true };

        if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true && brokenSendMany)
            throw new InvalidOperationException("payoutOutboxEnabled requires sendmany support");

        if(!brokenSendMany)
        {
            if(extraPoolPaymentProcessingConfig?.MinersPayTxFees == true)
            {
                var subtractFeesFrom = amounts.Keys.ToArray();

                if(!poolConfig.Template.As<BitcoinTemplate>().HasMasterNodes)
                {
                    args = new object[]
                    {
                        string.Empty, // default account
                        amounts, // addresses and associated amounts
                        1, // only spend funds covered by this many confirmations
                        comment, // tx comment
                        subtractFeesFrom, // distribute transaction fee equally over all recipients
                    };
                }

                else
                {
                    args = new object[]
                    {
                        string.Empty, // default account
                        amounts, // addresses and associated amounts
                        1, // only spend funds covered by this many confirmations
                        false, // Whether to add confirmations to transactions locked via InstantSend
                        comment, // tx comment
                        subtractFeesFrom, // distribute transaction fee equally over all recipients
                        false, // use_is: Send this transaction as InstantSend
                        false, // Use anonymized funds only
                    };
                }
            }

            else
            {
                args = new object[]
                {
                    string.Empty, // default account
                    amounts, // addresses and associated amounts
                };
            }

            if(extraPoolPaymentProcessingConfig?.PayoutOutboxEnabled == true)
            {
                using var operationBudget = payoutOutbox.CreateOperationBudget(ct);
                var sideEffectIdentity = await ProbePayoutSideEffectIdentityAsync(operationBudget.Token);
                var sourceKey = string.Join('\n', balances
                    .Where(x => x.Amount > 0)
                    .OrderBy(x => x.Address, StringComparer.Ordinal)
                    .Select(x => $"{x.Address}\0{x.Amount.ToString("G29", CultureInfo.InvariantCulture)}\0" +
                        x.Updated.ToUniversalTime().Ticks));
                var outputs = amounts.Select(x => new PayoutOutboxOutput(x.Key, x.Value)).ToArray();
                var reservations = openBatch?.Status == PayoutOutboxStatus.Prepared
                    ? PayoutOutboxRecoveryPolicy.CreateReservations(openBatch, balances,
                        openBatch.Updated)
                    : PayoutOutboxRecoveryPolicy.CreateReservations(outputs, balances, clock.Now);
                var intent = CreateOutboxIntent(openBatch, poolConfig.Id, coin.Symbol, sourceKey,
                    outputs, sideEffectIdentity, reservations, paymentGeneration, clock.Now);
                var originalByAddress = balances.ToDictionary(x => x.Address, StringComparer.Ordinal);
                var paidBalances = amounts.Select(x => new Balance
                {
                    PoolId = poolConfig.Id,
                    Address = x.Key,
                    Amount = x.Value,
                    Created = originalByAddress.TryGetValue(x.Key, out var current)
                        ? current.Created : openBatch.Updated,
                    Updated = current?.Updated ?? openBatch.Updated,
                }).ToArray();

                args = CorrelateSendManyArgs(args,
                    extraPoolPaymentProcessingConfig?.MinersPayTxFees == true,
                    poolConfig.Template.As<BitcoinTemplate>().HasMasterNodes,
                    intent.GetCorrelationComment(comment));

                var broadcast = await payoutOutbox.BroadcastAsync(intent,
                    reservations,
                    ProbePayoutSideEffectIdentityAsync,
                    token => BroadcastSendManyAsync(args, token), operationBudget);

                if(broadcast.Status == PayoutOutboxStatus.Completed)
                    return;

                if(broadcast.Status != PayoutOutboxStatus.Broadcast ||
                    string.IsNullOrWhiteSpace(broadcast.TransactionId))
                    throw new InvalidOperationException($"Payout batch {intent.BatchKey} requires reconciliation ({broadcast.Status})");

                await PersistPaymentsAsync(paidBalances, broadcast.TransactionId,
                    (con, tx) => payoutOutboxRepository.MarkCompletedAsync(con, tx, intent.BatchKey,
                        broadcast.TransactionId, CancellationToken.None));

                NotifyPayoutSuccess(poolConfig.Id, paidBalances, new[] { broadcast.TransactionId }, null);
                return;
            }

            var didUnlockWallet = false;

            // send command
            tryTransfer:
            var result = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendMany, ct, args);

            if(result.Error == null)
            {
                if(didUnlockWallet)
                {
                    // lock wallet
                    logger.Info(() => $"[{LogCategory}] Locking wallet");
                    await rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletLock, ct);
                }

                // check result
                var txId = result.Response;

                if(string.IsNullOrEmpty(txId))
                    logger.Error(() => $"[{LogCategory}] {BitcoinCommands.SendMany} did not return a transaction id!");
                else
                    logger.Info(() => $"[{LogCategory}] Payment transaction id: {txId}");

                await PersistPaymentsAsync(balances, txId);

                NotifyPayoutSuccess(poolConfig.Id, balances, new[]
                {
                    txId
                }, null);
            }

            else
            {
                if(result.Error.Code == (int) BitcoinRPCErrorCode.RPC_WALLET_UNLOCK_NEEDED && !didUnlockWallet)
                {
                    if(!string.IsNullOrEmpty(extraPoolPaymentProcessingConfig?.WalletPassword))
                    {
                        logger.Info(() => $"[{LogCategory}] Unlocking wallet");

                        var unlockResult = await rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletPassphrase, ct, new[]
                        {
                            extraPoolPaymentProcessingConfig.WalletPassword,
                            (object) 5 // unlock for N seconds
                        });

                        if(unlockResult.Error == null)
                        {
                            didUnlockWallet = true;
                            goto tryTransfer;
                        }

                        else
                            logger.Error(() => $"[{LogCategory}] {BitcoinCommands.WalletPassphrase} returned error: {result.Error.Message} code {result.Error.Code}");
                    }

                    else
                        logger.Error(() => $"[{LogCategory}] Wallet is locked but walletPassword was not configured. Unable to send funds.");
                }

                else
                {
                    logger.Error(() => $"[{LogCategory}] {BitcoinCommands.SendMany} returned error: {result.Error.Message} code {result.Error.Code}");

                    NotifyPayoutFailure(poolConfig.Id, balances, $"{BitcoinCommands.SendMany} returned error: {result.Error.Message} code {result.Error.Code}", null);
                }
            }
        }

        else
        {
            var txFailures = new List<Tuple<KeyValuePair<string, decimal>, Exception>>();
            var successBalances = new Dictionary<Balance, string>();

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = 8,
                CancellationToken = ct
            };

            await Parallel.ForEachAsync(amounts, parallelOptions, async (x, _ct) =>
            {
                var (address, amount) = x;

                await Guard(async () =>
                {
                    // use a common id for all log entries related to this transfer
                    var transferId = CorrelationIdGenerator.GetNextId();

                    logger.Info(()=> $"[{LogCategory}] [{transferId}] Sending {FormatAmount(amount)} to {address}");

                    var result = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendToAddress, ct, new object[]
                    {
                        address,
                        amount,
                    });

                    // check result
                    var txId = result.Response;

                    if(result.Error != null)
                        throw new Exception($"[{transferId}] {BitcoinCommands.SendToAddress} returned error: {result.Error.Message} code {result.Error.Code}");

                    if(string.IsNullOrEmpty(txId))
                        throw new Exception($"[{transferId}] {BitcoinCommands.SendToAddress} did not return a transaction id!");
                    else
                        logger.Info(() => $"[{LogCategory}] [{transferId}] Payment transaction id: {txId}");

                    successBalances.Add(new Balance
                    {
                        PoolId = poolConfig.Id,
                        Address = address,
                        Amount = amount,
                    }, txId);
                }, ex =>
                {
                    txFailures.Add(Tuple.Create(x, ex));
                });
            });

            if(successBalances.Any())
            {
                await PersistPaymentsAsync(successBalances);

                NotifyPayoutSuccess(poolConfig.Id, successBalances.Keys.ToArray(), successBalances.Values.ToArray(), null);
            }

            if(txFailures.Any())
            {
                var failureBalances = txFailures.Select(x=> new Balance { Amount = x.Item1.Value }).ToArray();
                var error = string.Join(", ", txFailures.Select(x => $"{x.Item1.Key} {FormatAmount(x.Item1.Value)}: {x.Item2.Message}"));

                logger.Error(()=> $"[{LogCategory}] Failed to transfer the following balances: {error}");

                NotifyPayoutFailure(poolConfig.Id, failureBalances, error, null);
            }
        }
    }

    internal static object[] CorrelateSendManyArgs(object[] args, bool minersPayTxFees,
        bool hasMasterNodes, string correlationComment)
    {
        if(args == null || args.Length < 2)
            throw new ArgumentException("sendmany arguments must include account and amounts", nameof(args));
        if(string.IsNullOrWhiteSpace(correlationComment))
            throw new ArgumentException("Payout correlation comment is required", nameof(correlationComment));

        if(!minersPayTxFees)
            return hasMasterNodes
                ? [args[0], args[1], 1, false, correlationComment]
                : [args[0], args[1], 1, correlationComment];

        var commentIndex = hasMasterNodes ? 4 : 3;
        if(args.Length <= commentIndex)
            throw new InvalidOperationException("Unexpected sendmany argument layout for payout outbox");

        args[commentIndex] = correlationComment;
        return args;
    }

    internal static decimal NormalizePayoutAmount(decimal amount, int decimalPlaces)
    {
        if(decimalPlaces is < 0 or > 28)
            throw new ArgumentOutOfRangeException(nameof(decimalPlaces));

        // A payout must never exceed its ledger reservation. Midpoint rounding can round the
        // final supported decimal place up and make the outbox balance CAS fail before broadcast.
        var quantum = new decimal(1, 0, 0, false, (byte) decimalPlaces);
        return amount - amount % quantum;
    }

    internal static bool ShouldCompleteOpenBatch(PayoutOutboxRecord openBatch, string expectedCoin)
    {
        if(!string.Equals(openBatch.Coin, expectedCoin, StringComparison.Ordinal))
            throw new InvalidOperationException($"Open payout batch {openBatch.BatchKey} has unexpected coin {openBatch.Coin}");

        return openBatch.Status switch
        {
            PayoutOutboxStatus.Prepared => false,
            PayoutOutboxStatus.Broadcast when !string.IsNullOrWhiteSpace(openBatch.TransactionId) => true,
            _ => throw new InvalidOperationException(
                $"Open payout batch {openBatch.BatchKey} requires reconciliation ({openBatch.Status})"),
        };
    }

    internal static PayoutOutboxIntent CreateOutboxIntent(PayoutOutboxRecord openBatch, string poolId,
        string coin, string sourceKey, IEnumerable<PayoutOutboxOutput> outputs,
        PayoutSideEffectIdentity sideEffectIdentity, IEnumerable<PayoutBalanceReservation> reservations,
        string paymentGeneration, DateTime now)
    {
        if(openBatch?.Status != PayoutOutboxStatus.Prepared)
            return PayoutOutboxIntent.Create(poolId, coin, sourceKey, outputs, sideEffectIdentity,
                reservations, paymentGeneration, now);

        return new PayoutOutboxIntent
        {
            BatchKey = openBatch.BatchKey,
            SourceKey = openBatch.SourceKey,
            PoolId = openBatch.PoolId,
            Coin = openBatch.Coin,
            Outputs = openBatch.Outputs,
            Reservations = openBatch.Reservations,
            PaymentGeneration = openBatch.PaymentGeneration,
            SideEffectIdentity = openBatch.SideEffectIdentity,
            Created = openBatch.Created,
            Updated = openBatch.Updated,
        };
    }

    private async Task<PayoutSideEffectIdentity> ProbePayoutSideEffectIdentityAsync(CancellationToken ct)
    {
        var network = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.GetBlockHash, ct,
            new object[] { 0 });
        if(network.Error != null || string.IsNullOrWhiteSpace(network.Response))
            throw new InvalidOperationException($"Payout network identity probe failed: {network.Error?.Message}");

        var address = await rpcClient.ExecuteAsync<AddressInfo>(logger, BitcoinCommands.GetAddressInfo, ct,
            new object[] { poolConfig.Address });
        RpcResponse<ValidateAddressResponse> legacyAddress = null;
        if(address.Error?.Code == -32601)
        {
            legacyAddress = await rpcClient.ExecuteAsync<ValidateAddressResponse>(logger,
                BitcoinCommands.ValidateAddress, ct, new object[] { poolConfig.Address });
            if(legacyAddress.Error != null || legacyAddress.Response == null)
                throw new InvalidOperationException(
                    $"Payout legacy wallet identity probe failed: {legacyAddress.Error?.Message}");
        }
        else if(address.Error != null || address.Response == null)
            throw new InvalidOperationException($"Payout wallet identity probe failed: {address.Error?.Message}");

        var wallet = await rpcClient.ExecuteAsync<BitcoinWalletInfo>(logger, BitcoinCommands.GetWalletInfo, ct);
        if(wallet.Error != null || wallet.Response == null)
            throw new InvalidOperationException($"Payout wallet context probe failed: {wallet.Error?.Message}");

        var daemonId = PayoutSideEffectIdentityPolicy.CreateDaemonId(poolConfig.Daemons);
        return legacyAddress != null
            ? PayoutSideEffectIdentityPolicy.CreateFromLegacyValidateAddress(network.Response, daemonId,
                poolConfig.Address, legacyAddress.Response, wallet.Response)
            : PayoutSideEffectIdentityPolicy.Create(network.Response, daemonId, poolConfig.Address,
                address.Response, wallet.Response);
    }

    private async Task<string> BroadcastSendManyAsync(object[] args, CancellationToken ct)
    {
        var didUnlockWallet = false;
        try
        {
            while(true)
            {
                var result = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendMany, ct, args);
                if(result.Error == null)
                {
                    if(string.IsNullOrWhiteSpace(result.Response))
                        throw new InvalidOperationException($"{BitcoinCommands.SendMany} did not return a transaction id");

                    logger.Info(() => $"[{LogCategory}] Payment transaction id: {result.Response}");
                    return result.Response;
                }

                if(result.Error.Code == (int) BitcoinRPCErrorCode.RPC_WALLET_UNLOCK_NEEDED && !didUnlockWallet &&
                    !string.IsNullOrEmpty(extraPoolPaymentProcessingConfig?.WalletPassword))
                {
                    logger.Info(() => $"[{LogCategory}] Unlocking wallet");
                    var unlock = await rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletPassphrase, ct,
                        new object[] { extraPoolPaymentProcessingConfig.WalletPassword, 5 });
                    if(unlock.Error == null)
                    {
                        didUnlockWallet = true;
                        continue;
                    }

                    throw new InvalidOperationException($"{BitcoinCommands.WalletPassphrase} returned error: " +
                        $"{unlock.Error.Message} code {unlock.Error.Code}");
                }

                throw new InvalidOperationException($"{BitcoinCommands.SendMany} returned error: " +
                    $"{result.Error.Message} code {result.Error.Code}");
            }
        }
        finally
        {
            if(didUnlockWallet)
            {
                logger.Info(() => $"[{LogCategory}] Locking wallet");
                await rpcClient.ExecuteAsync<JToken>(logger, BitcoinCommands.WalletLock, CancellationToken.None);
            }
        }
    }

    public double AdjustBlockEffort(double effort)
    {
        return effort;
    }

    #endregion // IPayoutHandler
}
