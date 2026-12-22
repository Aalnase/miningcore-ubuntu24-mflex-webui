using System.Net;
using System.Security.Cryptography;
using System.Text;
using Miningcore.Persistence.Model;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Bitcoin;

internal static class AuxPowRecoveryPolicy
{
    internal static string NormalizeNetworkId(string networkId)
    {
        if(networkId?.Length != 64 ||
            networkId.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException("AuxPoW child network genesis identity is invalid");
        return networkId;
    }

    internal static bool UsesDurableLedger(bool auxPowEnabled) => auxPowEnabled;

    internal static bool IsRpcStartupProbeReady(bool hasTemplate, bool? known) =>
        hasTemplate && known == false;

    internal static bool IsTemplateChainIdValid(int templateChainId, int configuredChainId) =>
        templateChainId > 0 && configuredChainId > 0 && templateChainId == configuredChainId;

    internal static string NormalizeDaemonId(string rpcUrl)
    {
        if(!Uri.TryCreate(rpcUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("AuxPoW child daemon endpoint identity is invalid");

        var canonical = uri.AbsoluteUri.TrimEnd('/');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static string CreateDaemonSetId(IEnumerable<string> rpcUrls)
    {
        var daemonIds = rpcUrls?.Select(NormalizeDaemonId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if(daemonIds == null || daemonIds.Length == 0 ||
            daemonIds.Distinct(StringComparer.Ordinal).Count() != daemonIds.Length)
            throw new InvalidOperationException("AuxPoW parent daemon endpoint identity is invalid");
        var canonical = string.Concat(daemonIds.Select(x => $"{x.Length}:{x}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }


    internal static AuxPowCandidate CreateCandidate(string poolId, string parentNetworkId, string parentDaemonId,
        string auxiliaryChain, int auxiliaryChainId, string auxiliaryNetworkId, string auxiliaryDaemonId, string blockHash,
        string parentBlockHash, string auxPowPayload, long coinbaseValue,
        RewardSnapshot rewardSnapshot, bool fbPayoutRoutingConfigured, DateTime created)
    {
        if(fbPayoutRoutingConfigured && rewardSnapshot == null)
            throw new InvalidOperationException("AuxPoW payout snapshot is missing");
        if(string.IsNullOrWhiteSpace(auxiliaryChain) || auxiliaryChainId <= 0)
            throw new InvalidOperationException("AuxPoW chain identity is missing");
        var normalizedDaemonId = NormalizeIdentityHash(auxiliaryDaemonId, "child daemon");

        rewardSnapshot ??= new RewardSnapshot(MergeMiningPayoutMode.UnroutedAuxPow, null, null);

        return new AuxPowCandidate
        {
            PoolId = poolId,
            ParentNetworkId = NormalizeIdentityHash(parentNetworkId, "parent network"),
            ParentDaemonId = NormalizeIdentityHash(parentDaemonId, "parent daemon"),
            AuxiliaryChain = auxiliaryChain.Trim().ToLowerInvariant(),
            AuxiliaryChainId = auxiliaryChainId,
            AuxiliaryNetworkId = NormalizeNetworkId(auxiliaryNetworkId),
            AuxiliaryDaemonId = normalizedDaemonId,
            BlockHash = blockHash,
            ParentBlockHash = parentBlockHash,
            AuxPowPayload = auxPowPayload,
            AuxPowPayloadHash = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(auxPowPayload))),
            CoinbaseValue = coinbaseValue,
            RewardSnapshot = rewardSnapshot,
            Created = created,
        };
    }

    internal static string NormalizeIdentityHash(string identity, string name)
    {
        if(identity?.Length != 64 ||
            identity.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException($"AuxPoW {name} identity is invalid");
        return identity;
    }

    internal static bool? ParseBlockKnownResponse(HttpStatusCode statusCode, string body)
    {
        if(string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            var rpcResponse = JObject.Parse(body);
            var error = rpcResponse["error"];
            if(error != null && error.Type != JTokenType.Null)
                return error.Value<int?>("code") == -5 ? false : null;

            if((int) statusCode < 200 || (int) statusCode >= 300)
                return null;

            var result = rpcResponse["result"];
            return result != null && result.Type != JTokenType.Null ? true : null;
        }
        catch
        {
            return null;
        }
    }
}
