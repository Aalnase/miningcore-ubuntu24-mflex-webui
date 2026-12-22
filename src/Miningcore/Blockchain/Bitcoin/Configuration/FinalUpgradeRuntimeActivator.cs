using Miningcore.Configuration;
using Miningcore.Extensions;
using Newtonsoft.Json.Linq;
using System.Security.Cryptography;

namespace Miningcore.Blockchain.Bitcoin.Configuration;

public sealed record FinalUpgradeActivationResult(string ConfigSha256,
    string[] PaymentProcessingEnabledPoolIds, string[] FbEnabledPoolIds);

/// <summary>
/// Applies the payout-related fields of an already committed final upgrade configuration to the
/// running process. This permits held health validation and final activation with one Miningcore
/// process start. The on-disk configuration remains the durable source of truth for recovery.
/// </summary>
public static class FinalUpgradeRuntimeActivator
{
    public const string ProductionConfigPath = "/etc/miningcore/config.json";

    private sealed record DesiredPoolState(PoolConfig Runtime, bool PaymentEnabled,
        bool FbEnabled, bool CurrentPaymentEnabled, bool CurrentFbEnabled);

    private static readonly object activationSync = new();

    public static FinalUpgradeActivationResult Apply(ClusterConfig runtimeConfig,
        FbRuntimeActivationState fbActivationState, string expectedConfigSha256,
        string configPath = ProductionConfigPath)
    {
        ArgumentNullException.ThrowIfNull(runtimeConfig);
        ArgumentNullException.ThrowIfNull(fbActivationState);
        if(string.IsNullOrWhiteSpace(expectedConfigSha256) || expectedConfigSha256.Length != 64 ||
            expectedConfigSha256.Any(ch => !char.IsAsciiHexDigit(ch) || char.IsUpper(ch)))
            throw new ArgumentException("Committed final configuration digest is malformed",
                nameof(expectedConfigSha256));
        if(string.IsNullOrWhiteSpace(configPath) || !Path.IsPathFullyQualified(configPath))
            throw new ArgumentException("Committed final configuration path must be absolute", nameof(configPath));

        lock(activationSync)
        {
            var configBytes = File.ReadAllBytes(configPath);
            var expectedDigest = Convert.FromHexString(expectedConfigSha256);
            var actualDigest = SHA256.HashData(configBytes);
            if(!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest))
                throw new InvalidOperationException("Committed final configuration digest does not match");

            var finalConfig = JObject.Parse(System.Text.Encoding.UTF8.GetString(configBytes));
            if(finalConfig.SelectToken("paymentProcessing.enabled")?.Value<bool?>() != true)
                throw new InvalidOperationException("Final configuration disables global payment processing");

            var finalPools = finalConfig["pools"] as JArray ??
                throw new InvalidOperationException("Final configuration has no pool list");
            var enabledFinalPools = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach(var token in finalPools.OfType<JObject>().Where(pool => pool["enabled"]?.Value<bool?>() == true))
            {
                var id = token["id"]?.Value<string>();
                if(string.IsNullOrWhiteSpace(id) || !enabledFinalPools.TryAdd(id, token))
                    throw new InvalidOperationException("Final configuration has an invalid or duplicate enabled pool ID");
            }

            var runtimePools = runtimeConfig.Pools?.Where(pool => pool.Enabled)
                .OrderBy(pool => pool.Id, StringComparer.Ordinal).ToArray() ?? [];
            var runtimeIds = runtimePools.Select(pool => pool.Id).ToArray();
            if(runtimeIds.Length == 0 || !runtimeIds.SequenceEqual(
                    enabledFinalPools.Keys.OrderBy(id => id, StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidOperationException(
                    "Final configuration enabled-pool set differs from the running process");

            var desired = runtimePools.Select(runtime => CreateDesiredState(runtime,
                fbActivationState, enabledFinalPools[runtime.Id])).ToArray();
            var alreadyApplied = desired.All(state =>
                state.CurrentPaymentEnabled == state.PaymentEnabled &&
                state.CurrentFbEnabled == state.FbEnabled);
            if(!alreadyApplied)
            {
                var heldState = desired.All(state =>
                    !state.CurrentPaymentEnabled && !state.CurrentFbEnabled);
                if(!heldState)
                    throw new InvalidOperationException(
                        "Running payout state is neither fully held nor the committed final state");

                // Validate the complete target while every payment-processing execution gate is
                // still disabled. Only after all validation succeeds is the FB activation set
                // replaced, followed by the generation-fenced payment gates.
                foreach(var state in desired.Where(state => state.FbEnabled))
                    BitcoinPaymentProcessingSafety.ValidateFbRuntimeActivation(state.Runtime);
                foreach(var state in desired.Where(state => state.PaymentEnabled))
                    BitcoinPaymentProcessingSafety.ValidateEnabled(state.Runtime);

                fbActivationState.ReplaceEnabledPoolIds(desired.Where(state => state.FbEnabled)
                    .Select(state => state.Runtime.Id));
                foreach(var state in desired)
                    state.Runtime.PaymentProcessing.Enabled = state.PaymentEnabled;
            }

            return new(expectedConfigSha256,
                desired.Where(state => state.PaymentEnabled).Select(state => state.Runtime.Id).ToArray(),
                fbActivationState.SnapshotEnabledPoolIds());
        }
    }

    private static DesiredPoolState CreateDesiredState(PoolConfig runtime,
        FbRuntimeActivationState fbActivationState, JObject finalPool)
    {
        if(runtime.PaymentProcessing == null)
            throw new InvalidOperationException($"Running pool {runtime.Id} has no payment configuration");
        var finalPayment = finalPool["paymentProcessing"] as JObject ??
            throw new InvalidOperationException($"Final pool {runtime.Id} has no payment configuration");
        var paymentEnabledToken = finalPayment["enabled"];
        if(paymentEnabledToken?.Type != JTokenType.Boolean)
            throw new InvalidOperationException($"Final pool {runtime.Id} has no payment enabled state");
        var paymentEnabled = paymentEnabledToken.Value<bool>();
        var finalMinimum = finalPayment["minimumPayment"]?.Value<decimal?>() ??
            throw new InvalidOperationException($"Final pool {runtime.Id} has no minimum payment");
        if(finalMinimum != runtime.PaymentProcessing.MinimumPayment)
            throw new InvalidOperationException(
                $"Final pool {runtime.Id} changes the running minimum payment");

        var runtimeFb = runtime.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()?.AuxPow?.FbFirstPayouts;
        var finalFbToken = finalPool.SelectToken("auxPow.fbFirstPayouts.enabled");
        if((runtimeFb == null) != (finalFbToken == null))
            throw new InvalidOperationException(
                $"Final pool {runtime.Id} changes FB payout configuration shape");
        if(finalFbToken != null && finalFbToken.Type != JTokenType.Boolean)
            throw new InvalidOperationException($"Final pool {runtime.Id} has an invalid FB enabled state");
        var fbEnabled = finalFbToken?.Value<bool>() ?? false;
        if(fbEnabled && !paymentEnabled)
            throw new InvalidOperationException(
                $"Final pool {runtime.Id} enables FB while payment processing remains disabled");

        return new(runtime, paymentEnabled, fbEnabled, runtime.PaymentProcessing.Enabled,
            runtimeFb?.Enabled == true || fbActivationState.IsEnabled(runtime.Id));
    }
}
