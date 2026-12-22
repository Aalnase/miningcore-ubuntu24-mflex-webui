using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class FinalUpgradeRuntimeActivatorTests
{
    [Fact]
    public void Apply_ActivatesHashBoundFinalStateAndIsIdempotent()
    {
        var runtime = RuntimeConfig();
        var activation = new FbRuntimeActivationState();
        using var final = FinalConfig(paymentEnabled: true, fbEnabled: true);

        var first = FinalUpgradeRuntimeActivator.Apply(runtime, activation, final.Sha256, final.Path);
        var second = FinalUpgradeRuntimeActivator.Apply(runtime, activation, final.Sha256, final.Path);

        Assert.True(runtime.Pools[0].PaymentProcessing.Enabled);
        Assert.True(activation.IsEnabled("mflex"));
        Assert.Equal(new[] { "mflex" }, first.PaymentProcessingEnabledPoolIds);
        Assert.Equal(new[] { "mflex" }, first.FbEnabledPoolIds);
        Assert.Equal(first.ConfigSha256, second.ConfigSha256);
        Assert.Equal(first.PaymentProcessingEnabledPoolIds, second.PaymentProcessingEnabledPoolIds);
        Assert.Equal(first.FbEnabledPoolIds, second.FbEnabledPoolIds);
    }

    [Fact]
    public void Apply_WrongDigestLeavesEveryPayoutPathHeld()
    {
        var runtime = RuntimeConfig();
        var activation = new FbRuntimeActivationState();
        using var final = FinalConfig(paymentEnabled: true, fbEnabled: true);

        Assert.Throws<InvalidOperationException>(() => FinalUpgradeRuntimeActivator.Apply(runtime,
            activation, new string('0', 64), final.Path));

        Assert.False(runtime.Pools[0].PaymentProcessing.Enabled);
        Assert.False(activation.IsEnabled("mflex"));
    }

    [Fact]
    public void Apply_PartiallyMutatedRuntimeFailsClosed()
    {
        var runtime = RuntimeConfig();
        var activation = new FbRuntimeActivationState();
        runtime.Pools[0].PaymentProcessing.Enabled = true;
        using var final = FinalConfig(paymentEnabled: true, fbEnabled: true);

        Assert.Throws<InvalidOperationException>(() =>
            FinalUpgradeRuntimeActivator.Apply(runtime, activation, final.Sha256, final.Path));
        Assert.False(activation.IsEnabled("mflex"));
    }

    private static ClusterConfig RuntimeConfig() => new()
    {
        PaymentProcessing = new ClusterPaymentProcessingConfig { Enabled = true },
        Pools =
        [
            new PoolConfig
            {
                Id = "mflex",
                Coin = "mflex",
                Enabled = true,
                Template = new BitcoinTemplate { Family = CoinFamily.Bitcoin },
                PaymentProcessing = new PoolPaymentProcessingConfig
                {
                    Enabled = false,
                    MinimumPayment = 1000000000000m,
                    PayoutScheme = PayoutScheme.SOLO,
                    Extra = JObject.Parse("""
                    {
                      "payoutOutboxEnabled": true,
                      "payoutIntervalDays": 0
                    }
                    """).ToObject<Dictionary<string, object>>(),
                },
                Extra = JObject.Parse("""
                {
                  "auxPow": {
                    "enabled": true,
                    "rpcUrl": "http://127.0.0.1:8332/",
                    "rpcUser": "rpc-user",
                    "rpcPassword": "rpc-password",
                    "rewardAddress": "fb-reward",
                    "fbFirstPayouts": {
                      "enabled": false,
                      "minimumConfirmations": 100,
                      "minimumPayout": 1,
                      "paymentConfirmations": 1,
                      "minersPayTxFees": true
                    }
                  }
                }
                """).ToObject<Dictionary<string, object>>(),
            },
        ],
    };

    private static TemporaryFinalConfig FinalConfig(bool paymentEnabled, bool fbEnabled)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"miningcore-final-{Guid.NewGuid():N}.json");
        var json = $$"""
        {
          "paymentProcessing": { "enabled": true },
          "pools": [
            {
              "id": "mflex",
              "enabled": true,
              "paymentProcessing": {
                "enabled": {{paymentEnabled.ToString().ToLowerInvariant()}},
                "minimumPayment": 1000000000000
              },
              "auxPow": {
                "fbFirstPayouts": { "enabled": {{fbEnabled.ToString().ToLowerInvariant()}} }
              }
            }
          ]
        }
        """;
        File.WriteAllText(path, json);
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return new(path, sha256);
    }

    private sealed record TemporaryFinalConfig(string Path, string Sha256) : IDisposable
    {
        public void Dispose() => File.Delete(Path);
    }
}
