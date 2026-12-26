using System.Collections.Generic;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Mining;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinPaymentProcessingConfigTests
{
    [Fact]
    public void Deserialize_OutboxSchedule_UsesCamelCaseConfiguration()
    {
        const string json = "{\"payoutOutboxEnabled\":true,\"payoutIntervalDays\":7}";

        var config = JsonConvert.DeserializeObject<BitcoinPoolPaymentProcessingConfigExtra>(json);

        Assert.True(config.PayoutOutboxEnabled);
        Assert.Equal(7, config.PayoutIntervalDays);
        Assert.Equal(0, config.PayoutIntervalHours);
        Assert.True(config.HasPayoutSchedule());
        var last = new System.DateTime(2026, 7, 1, 13, 20, 0, System.DateTimeKind.Utc);
        Assert.False(config.IsPayoutDue(last.AddDays(7).AddTicks(-1), last));
        Assert.True(config.IsPayoutDue(last.AddDays(7), last));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"payoutOutboxEnabled\":false}")]
    public void Validate_RejectsPaymentEnabledBitcoinPoolWithoutDurableOutbox(string extraJson)
    {
        var config = new PoolConfig
        {
            Id = "btc",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse(extraJson).ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("payoutOutboxEnabled=true", ex.Message);
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(-1, 0)]
    [InlineData(0, -4)]
    [InlineData(0, 3)]
    public void Validate_RejectsConflictingOrUnsupportedIntervals(int days, int hours)
    {
        var pool = new PoolConfig
        {
            Id = "btc",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = new Dictionary<string, object>
                {
                    ["payoutOutboxEnabled"] = true,
                    ["payoutIntervalDays"] = days,
                    ["payoutIntervalHours"] = hours,
                },
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() => BitcoinPaymentProcessingSafety.Validate(pool));
        Assert.Contains("payoutInterval", ex.Message);
    }

    [Fact]
    public void Validate_AcceptsPaymentEnabledBitcoinPoolWithDurableOutbox()
    {
        var config = new PoolConfig
        {
            Id = "btc",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        BitcoinPaymentProcessingSafety.Validate(config);
    }

    [Theory]
    [InlineData(CoinFamily.Ethereum)]
    [InlineData(CoinFamily.Ergo)]
    [InlineData(CoinFamily.Kaspa)]
    [InlineData(CoinFamily.Xelis)]
    public void Validate_RejectsPaymentHandlersWithoutDurableOutbox(CoinFamily family)
    {
        var config = new PoolConfig
        {
            Id = family.ToString().ToLowerInvariant(),
            Template = new BitcoinTemplate { Family = family },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("durable payout outbox support is not implemented", ex.Message);
    }

    [Fact]
    public void Validate_RejectsNativeEquihashPaymentsUntilDurableOutboxIsSupported()
    {
        var config = new PoolConfig
        {
            Id = "zec",
            Template = new EquihashCoinTemplate
            {
                Family = CoinFamily.Equihash,
                UseBitcoinPayoutHandler = false,
            },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("durable payout outbox support is not implemented", ex.Message);
    }

    [Fact]
    public void ValidateEnabledPools_ResolvesTemplatesBeforeRejectingNativeEquihashPayments()
    {
        var pool = new PoolConfig
        {
            Id = "zec",
            Coin = "zec",
            Enabled = true,
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };
        var cluster = new ClusterConfig { Pools = [pool] };
        var templates = new Dictionary<string, CoinTemplate>
        {
            ["zec"] = new EquihashCoinTemplate
            {
                Family = CoinFamily.Equihash,
                UseBitcoinPayoutHandler = false,
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.ResolveAndValidateEnabledPools(cluster, templates));

        Assert.Same(templates["zec"], pool.Template);
        Assert.Contains("durable payout outbox support is not implemented", ex.Message);
    }

    [Fact]
    public void ResolvePayoutHandlerFamily_ReturnsImmutableDispatchDecision()
    {
        Assert.Equal(CoinFamily.Bitcoin,
            BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(new BitcoinTemplate
            {
                Family = CoinFamily.Bitcoin,
            }));
        Assert.Equal(CoinFamily.Nexa,
            BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(new BitcoinTemplate
            {
                Family = CoinFamily.Nexa,
            }));
        Assert.Equal(CoinFamily.Bitcoin,
            BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(new ProgpowCoinTemplate
            {
                Family = CoinFamily.Progpow,
            }));
        Assert.Equal(CoinFamily.Equihash,
            BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(new EquihashCoinTemplate
            {
                Family = CoinFamily.Equihash,
                UseBitcoinPayoutHandler = true,
            }));
        Assert.Equal(CoinFamily.Equihash,
            BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(new EquihashCoinTemplate
            {
                Family = CoinFamily.Equihash,
                UseBitcoinPayoutHandler = false,
            }));
    }

    [Fact]
    public void Validate_RejectsEquihashBitcoinHandlerUntilItsOutboxPathSupportsTheTemplate()
    {
        var config = new PoolConfig
        {
            Id = "zec-bitcoin-handler",
            Template = new EquihashCoinTemplate
            {
                Family = CoinFamily.Equihash,
                UseBitcoinPayoutHandler = true,
            },
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("durable payout outbox support is not implemented", ex.Message);
    }

    [Fact]
    public void SupportsFbPayoutProcessor_AcceptsOnlyBitcoinFamilyTemplates()
    {
        Assert.True(BitcoinPaymentProcessingSafety.SupportsFbPayoutProcessor(
            new BitcoinTemplate { Family = CoinFamily.Bitcoin }));
        Assert.False(BitcoinPaymentProcessingSafety.SupportsFbPayoutProcessor(
            new EquihashCoinTemplate { Family = CoinFamily.Equihash, UseBitcoinPayoutHandler = false }));
        Assert.False(BitcoinPaymentProcessingSafety.SupportsFbPayoutProcessor(
            new EquihashCoinTemplate { Family = CoinFamily.Equihash, UseBitcoinPayoutHandler = true }));
        Assert.False(BitcoinPaymentProcessingSafety.SupportsFbPayoutProcessor(
            new BitcoinTemplate { Family = CoinFamily.Nexa }));
    }

    [Fact]
    public void Validate_RejectsInvalidFbPayoutConfigurationBeforeHostedServicesStart()
    {
        var config = new PoolConfig
        {
            Id = "fb",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            Extra = JObject.Parse("""
                {"auxPow":{"enabled":true,"rpcUrl":"http://127.0.0.1:8332","rpcUser":"user",
                "rpcPassword":"password","rewardAddress":"reward",
                "fbFirstPayouts":{"enabled":true,"minimumPayout":0}}}
                """).ToObject<Dictionary<string, object>>(),
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                PayoutScheme = PayoutScheme.SOLO,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("FB minimum payout must be positive", ex.Message);
    }

    [Fact]
    public void ValidateFbRuntimeActivation_UsesParentSchedule()
    {
        var pool = new PoolConfig
        {
            Id = "btc",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            Extra = JObject.Parse("""
                {"auxPow":{"enabled":true,"rpcUrl":"http://127.0.0.1:8332","rpcUser":"user",
                "rpcPassword":"password","rewardAddress":"reward",
                "fbFirstPayouts":{"enabled":false,"minimumPayout":1,"minimumConfirmations":1,
                "paymentConfirmations":1,"minersPayTxFees":true}}}
                """).ToObject<Dictionary<string, object>>(),
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                PayoutScheme = PayoutScheme.SOLO,
                Extra = new Dictionary<string, object> { ["payoutOutboxEnabled"] = true, ["payoutIntervalHours"] = 4 },
            },
        };

        BitcoinPaymentProcessingSafety.Validate(pool);
        BitcoinPaymentProcessingSafety.ValidateFbRuntimeActivation(pool);
        pool.PaymentProcessing.Extra["payoutIntervalDays"] = 1;
        var ex = Assert.Throws<PoolStartupException>(() => BitcoinPaymentProcessingSafety.ValidateFbRuntimeActivation(pool));
        Assert.Contains("payoutIntervalHours", ex.Message);
    }

    [Fact]
    public void Validate_RejectsFbMinimumPayoutBelowExactOneCoinThreshold()
    {
        var config = new PoolConfig
        {
            Id = "fb",
            Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
            Extra = JObject.Parse("""
                {"auxPow":{"enabled":true,"rpcUrl":"http://127.0.0.1:8332","rpcUser":"user",
                "rpcPassword":"password","rewardAddress":"reward",
                "fbFirstPayouts":{"enabled":true,"minimumPayout":0.0001,"minimumConfirmations":1,
                "paymentConfirmations":1,"minersPayTxFees":true}}}
                """).ToObject<Dictionary<string, object>>(),
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = true,
                PayoutScheme = PayoutScheme.SOLO,
                Extra = JObject.Parse("{\"payoutOutboxEnabled\":true}")
                    .ToObject<Dictionary<string, object>>(),
            },
        };

        var ex = Assert.Throws<PoolStartupException>(() =>
            BitcoinPaymentProcessingSafety.Validate(config));

        Assert.Contains("FB minimum payout must be exactly 1 FB", ex.Message);
    }
}
