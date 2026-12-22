using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;

namespace Miningcore.Blockchain.Bitcoin;

internal static class PayoutSideEffectIdentityPolicy
{
    internal static PayoutSideEffectIdentity CreateFromLegacyValidateAddress(string networkId, string daemonId,
        string expectedWalletAddress, ValidateAddressResponse addressInfo, BitcoinWalletInfo walletInfo)
    {
        if(addressInfo?.IsValid != true)
            throw new InvalidOperationException("Payout wallet ownership identity is unavailable");

        return Create(networkId, daemonId, expectedWalletAddress, new AddressInfo
        {
            Address = addressInfo.Address,
            ScriptPubKey = addressInfo.ScriptPubKey,
            IsMine = addressInfo.IsMine,
            IsWatchOnly = addressInfo.IsWatchOnly,
            IsScript = addressInfo.IsScript,
        }, walletInfo);
    }

    internal static PayoutSideEffectIdentity Create(string networkId, string daemonId,
        string expectedWalletAddress, AddressInfo addressInfo, BitcoinWalletInfo walletInfo)
    {
        var network = AuxPowRecoveryPolicy.NormalizeIdentityHash(networkId, "payout network");
        var daemon = AuxPowRecoveryPolicy.NormalizeIdentityHash(daemonId, "payout daemon");
        var address = expectedWalletAddress;
        var observedAddress = addressInfo?.Address;
        var script = addressInfo?.ScriptPubKey;
        var descriptor = ExactOptionalText(addressInfo?.Descriptor);
        var parentDescriptor = ExactOptionalText(addressInfo?.ParentDescriptor);
        var hdSeedId = ExactOptionalHex(addressInfo?.HdSeedId, null);
        var hdMasterFingerprint = ExactOptionalHex(addressInfo?.HdMasterFingerprint, 8);
        var walletName = walletInfo?.WalletName;
        var walletFormat = walletInfo?.Format ?? string.Empty;
        var walletDescriptors = walletInfo?.Descriptors switch
        {
            true => "true",
            false => "false",
            null => "unknown",
        };
        var privateKeysEnabled = walletInfo?.PrivateKeysEnabled switch
        {
            true => "true",
            false => "false",
            null => "unknown",
        };

        if(string.IsNullOrEmpty(address) || address != address.Trim() ||
            string.IsNullOrEmpty(observedAddress) || observedAddress != observedAddress.Trim() ||
            !string.Equals(observedAddress, address, StringComparison.Ordinal) ||
            addressInfo?.IsMine != true || addressInfo.IsWatchOnly ||
            string.IsNullOrEmpty(script) || script.Length % 2 != 0 ||
            script.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(walletName) || !string.Equals(walletName, walletName.Trim(), StringComparison.Ordinal) ||
            !string.Equals(walletFormat, walletFormat.Trim(), StringComparison.Ordinal) ||
            walletInfo.PrivateKeysEnabled == false)
            throw new InvalidOperationException("Payout wallet ownership identity is unavailable");

        var values = new[]
        {
            network, address, script, descriptor, parentDescriptor, hdSeedId, hdMasterFingerprint,
            walletName, walletFormat, walletDescriptors, privateKeysEnabled,
        };
        var walletMaterial = string.Concat(values.Select(value =>
            string.Concat(value.Length.ToString(CultureInfo.InvariantCulture), ":", value)));
        var wallet = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(walletMaterial)));
        return PayoutSideEffectIdentity.Normalize(new(network, daemon, wallet));
    }

    private static string ExactOptionalText(string value)
    {
        value ??= string.Empty;
        if(value != value.Trim())
            throw new InvalidOperationException("Payout wallet ownership identity is unavailable");
        return value;
    }

    private static string ExactOptionalHex(string value, int? requiredLength)
    {
        value = ExactOptionalText(value);
        if(value.Length == 0)
            return value;
        if((requiredLength.HasValue && value.Length != requiredLength.Value) || value.Length % 2 != 0 ||
            value.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException("Payout wallet ownership identity is unavailable");
        return value;
    }

    internal static string CreateDaemonId(DaemonEndpointConfig[] endpoints)
    {
        if(endpoints?.Length != 1)
            throw new InvalidOperationException("Durable payout outbox requires exactly one wallet daemon endpoint");
        var endpoint = endpoints[0] ?? throw new InvalidOperationException("Payout daemon endpoint is missing");
        if(string.IsNullOrWhiteSpace(endpoint.Host) || endpoint.Port is < 1 or > 65535)
            throw new InvalidOperationException("Payout daemon endpoint is invalid");

        var scheme = endpoint.Ssl || endpoint.Http2 ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var path = string.IsNullOrWhiteSpace(endpoint.HttpPath)
            ? string.Empty
            : "/" + endpoint.HttpPath.Trim().TrimStart('/');
        return AuxPowRecoveryPolicy.NormalizeDaemonId($"{scheme}://{endpoint.Host.Trim()}:{endpoint.Port}{path}");
    }

    internal static string CreateDaemonId(string endpoint) =>
        AuxPowRecoveryPolicy.NormalizeDaemonId(endpoint);
}
