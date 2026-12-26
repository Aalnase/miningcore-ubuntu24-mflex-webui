using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;

namespace Miningcore.Blockchain.Bitcoin.Configuration;

public static class BitcoinPaymentProcessingSafety
{
    public static void ResolveAndValidateEnabledPools(ClusterConfig clusterConfig,
        IReadOnlyDictionary<string, CoinTemplate> coinTemplates)
    {
        foreach(var poolConfig in clusterConfig.Pools.Where(x => x.Enabled))
        {
            if(!coinTemplates.TryGetValue(poolConfig.Coin, out var template))
                throw new PoolStartupException(
                    $"Pool {poolConfig.Id} references undefined coin '{poolConfig.Coin}'", poolConfig.Id);

            poolConfig.Template = template;
            Validate(poolConfig);
        }
    }

    public static bool SupportsFbPayoutProcessor(CoinTemplate template) =>
        template?.Family == CoinFamily.Bitcoin;

    public static void Validate(PoolConfig poolConfig)
    {
        if(poolConfig?.PaymentProcessing?.Enabled != true)
            return;

        ValidateEnabled(poolConfig);
    }

    public static void ValidateEnabled(PoolConfig poolConfig)
    {
        ArgumentNullException.ThrowIfNull(poolConfig);
        ValidateEnabled(poolConfig, ResolvePayoutHandlerFamily(poolConfig.Template));
    }

    public static void ValidateEnabled(PoolConfig poolConfig, CoinFamily payoutHandlerFamily)
    {
        ArgumentNullException.ThrowIfNull(poolConfig);
        ArgumentNullException.ThrowIfNull(poolConfig.PaymentProcessing);

        if(payoutHandlerFamily is not (CoinFamily.Bitcoin or CoinFamily.Nexa))
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: {poolConfig.Template?.Family} payment processing is disabled because durable payout outbox support is not implemented",
                poolConfig.Id);

        var extra = poolConfig.PaymentProcessing.Extra
            .SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>();
        if(extra?.PayoutOutboxEnabled != true)
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: Bitcoin-family payment processing requires payoutOutboxEnabled=true",
                poolConfig.Id);

        if(extra.GetScheduleError() is { } error)
            throw new PoolStartupException($"Pool {poolConfig.Id}: {error}", poolConfig.Id);

        ValidateFbPayouts(poolConfig, extra);
    }

    public static void ValidateFbRuntimeActivation(PoolConfig poolConfig)
    {
        ArgumentNullException.ThrowIfNull(poolConfig);
        ArgumentNullException.ThrowIfNull(poolConfig.PaymentProcessing);
        var aux = poolConfig.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()?.AuxPow;
        if(aux?.Enabled != true || aux.FbFirstPayouts == null)
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: runtime FB activation requires a complete enabled AuxPoW configuration",
                poolConfig.Id);
        var extra = poolConfig.PaymentProcessing.Extra
            .SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>();
        ValidateFbPayouts(poolConfig, extra, true);
    }

    private static void ValidateFbPayouts(PoolConfig poolConfig,
        BitcoinPoolPaymentProcessingConfigExtra paymentConfig, bool runtimeActivation = false)
    {
        var aux = poolConfig.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()?.AuxPow;
        var config = aux?.FbFirstPayouts;
        if(aux?.Enabled != true || config == null || (!runtimeActivation && config.Enabled != true))
            return;

        void Reject(string message) =>
            throw new PoolStartupException($"Pool {poolConfig.Id}: {message}", poolConfig.Id);

        if(!SupportsFbPayoutProcessor(poolConfig.Template))
            Reject("FB payout routing is supported only for Bitcoin-family templates");
        if(poolConfig.PaymentProcessing.PayoutScheme != PayoutScheme.SOLO)
            Reject("FB finder-snapshot payouts require SOLO payout scheme");
        if(string.IsNullOrWhiteSpace(aux.RpcUrl) ||
            string.IsNullOrWhiteSpace(aux.RpcUser) ||
            string.IsNullOrWhiteSpace(aux.RpcPassword) ||
            string.IsNullOrWhiteSpace(aux.RewardAddress))
            Reject("FB payout routing requires a complete AuxPoW RPC configuration");
        if(paymentConfig?.PayoutOutboxEnabled != true)
            Reject("FB payout routing requires payoutOutboxEnabled");
        if(paymentConfig.GetScheduleError() is { } error)
            Reject(error);
        if(config.MinimumConfirmations < 1)
            Reject("FB minimum confirmations must be positive");
        if(config.PaymentConfirmations < 1)
            Reject("FB payment confirmations must be positive");
        if(config.MinimumPayout <= 0)
            Reject("FB minimum payout must be positive");
        if(config.MinimumPayout != FbPayoutPolicy.MinimumPayout)
            Reject("FB minimum payout must be exactly 1 FB");
        if(!config.MinersPayTxFees)
            Reject("FB payouts currently require minersPayTxFees to preserve reward accounting");
    }

    public static CoinFamily ResolvePayoutHandlerFamily(CoinTemplate template)
    {
        return template?.Family switch
        {
            CoinFamily.Progpow => CoinFamily.Bitcoin,
            { } family => family,
            _ => throw new PoolStartupException("Payment-processing template is missing", null),
        };
    }
}