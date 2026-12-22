using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Payments;
using Miningcore.Persistence.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Bitcoin;

/// <summary>
/// Authenticates a manually supplied transaction id against the configured wallet and
/// the exact durable payout intent. It never authorizes a retry or a new send.
/// </summary>
public sealed class BitcoinPayoutOutboxBroadcastVerifier(ClusterConfig clusterConfig) :
    IPayoutOutboxBroadcastVerifier
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(4) };

    public async Task<string> VerifyAsync(PayoutOutboxRecord record, string transactionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        if(!IsCanonicalId(record.BatchKey) || !IsCanonicalId(transactionId))
            throw new InvalidOperationException("Reconciliation identifiers must be canonical lowercase 64-hex values");
        if(record.SideEffectIdentity == null)
            throw new InvalidOperationException($"Payout batch {record.BatchKey} has no durable side-effect identity");

        var context = Resolve(record);
        var network = (await RpcAsync(context, "getblockhash", [0], ct)).Value<string>();
        var address = (await RpcAsync(context, "getaddressinfo", [context.RewardAddress], ct))
            .ToObject<AddressInfo>();
        var wallet = (await RpcAsync(context, "getwalletinfo", [], ct)).ToObject<BitcoinWalletInfo>();
        var liveIdentity = PayoutSideEffectIdentityPolicy.Create(network, context.DaemonId,
            context.RewardAddress, address, wallet);
        if(liveIdentity != record.SideEffectIdentity)
            throw new InvalidOperationException(
                $"Payout batch {record.BatchKey} network/daemon/wallet identity changed");

        var transaction = (await RpcAsync(context, "gettransaction", [transactionId], ct)) as JObject ??
            throw new InvalidOperationException("Wallet gettransaction did not return an object");
        var transactionEvidence = VerifyTransaction(transaction, transactionId, context.ExpectedComment,
            record.Outputs, context.SubtractFeesFromRecipients);

        var canonicalEvidence = string.Join('|',
            "MFLEX-PAYOUT-VERIFIED-BROADCAST-V1",
            record.BatchKey,
            transactionId,
            liveIdentity.NetworkId,
            liveIdentity.DaemonId,
            liveIdentity.WalletId,
            transactionEvidence);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalEvidence)));
        return $"wallet-rpc-v1:{digest}";
    }

    internal static string VerifyTransaction(JObject transaction, string transactionId,
        string expectedComment, IReadOnlyList<PayoutOutboxOutput> outputs,
        bool subtractFeesFromRecipients)
    {
        if(!string.Equals(transaction.Value<string>("txid"), transactionId, StringComparison.Ordinal))
            throw new InvalidOperationException("Wallet transaction id does not exactly match the request");
        if(!string.Equals(transaction.Value<string>("comment"), expectedComment, StringComparison.Ordinal))
            throw new InvalidOperationException("Wallet transaction comment does not bind the payout batch");
        if(transaction.Value<bool?>("abandoned") == true ||
            transaction.Value<int?>("confirmations") is < 0 ||
            transaction.Value<bool?>("trusted") == false)
            throw new InvalidOperationException("Wallet transaction is abandoned, conflicted, or untrusted");
        if(transaction["walletconflicts"] is JArray conflicts && conflicts.Count != 0)
            throw new InvalidOperationException("Wallet transaction has conflicts");

        var expectedOutputs = outputs?.ToArray() ?? [];
        Dictionary<string, decimal> expected;
        try
        {
            expected = expectedOutputs.ToDictionary(x => x.Address, x => x.Amount, StringComparer.Ordinal);
        }
        catch(ArgumentException ex)
        {
            throw new InvalidOperationException("Durable payout outputs contain duplicate recipients", ex);
        }
        if(expected.Count == 0 || expected.Any(x => string.IsNullOrEmpty(x.Key) || x.Value <= 0))
            throw new InvalidOperationException("Durable payout outputs are invalid");

        if(transaction["details"] is not JArray details || details.Count == 0)
            throw new InvalidOperationException("Wallet transaction has no send details");
        var actual = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach(var token in details)
        {
            if(token is not JObject detail ||
                !string.Equals(detail.Value<string>("category"), "send", StringComparison.Ordinal))
                throw new InvalidOperationException("Wallet transaction contains a non-send detail");
            var address = detail.Value<string>("address");
            var signedAmount = detail.Value<decimal?>("amount") ??
                throw new InvalidOperationException("Wallet transaction detail has no exact amount");
            if(string.IsNullOrEmpty(address) || signedAmount >= 0 || !expected.ContainsKey(address))
                throw new InvalidOperationException("Wallet transaction contains an unexpected recipient or amount");
            actual[address] = actual.GetValueOrDefault(address) + -signedAmount;
        }

        if(actual.Count != expected.Count || expected.Keys.Any(x => !actual.ContainsKey(x)))
            throw new InvalidOperationException("Wallet transaction recipient set does not match the payout intent");
        foreach(var pair in expected)
        {
            if(actual[pair.Key] <= 0 || actual[pair.Key] > pair.Value)
                throw new InvalidOperationException("Wallet transaction amount exceeds or omits a durable payout output");
        }

        var deduction = expected.Sum(x => x.Value) - actual.Sum(x => x.Value);
        if(!subtractFeesFromRecipients && deduction != 0)
            throw new InvalidOperationException("Wallet transaction amounts do not exactly match the payout intent");
        if(subtractFeesFromRecipients)
        {
            var fee = transaction.Value<decimal?>("fee") ??
                throw new InvalidOperationException("Fee-subtracted wallet transaction has no fee");
            var feeUnits = ToAtomicUnits(-fee, "wallet fee");
            if(fee >= 0 || feeUnits <= 0 || deduction != -fee)
                throw new InvalidOperationException("Recipient deductions do not exactly equal the wallet fee");

            var equalShare = feeUnits / expectedOutputs.Length;
            var remainder = feeUnits % expectedOutputs.Length;
            for(var index = 0; index < expectedOutputs.Length; index++)
            {
                var output = expectedOutputs[index];
                var outputUnits = ToAtomicUnits(output.Amount, "durable payout output");
                var expectedActualUnits = outputUnits - equalShare - (index == 0 ? remainder : 0);
                var actualUnits = ToAtomicUnits(actual[output.Address], "wallet transaction output");
                if(expectedActualUnits <= 0 || actualUnits != expectedActualUnits)
                    throw new InvalidOperationException(
                        "Wallet transaction does not distribute its fee exactly across every recipient");
            }
        }

        return string.Join(';', actual.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => $"{LengthPrefix(x.Key)}={x.Value.ToString("G29", CultureInfo.InvariantCulture)}"));
    }

    private VerificationContext Resolve(PayoutOutboxRecord record)
    {
        const string fbSuffix = ":fb";
        if(record.PoolId.EndsWith(fbSuffix, StringComparison.Ordinal))
        {
            var parentPoolId = record.PoolId[..^fbSuffix.Length];
            var pool = clusterConfig.Pools.SingleOrDefault(x =>
                string.Equals(x.Id, parentPoolId, StringComparison.Ordinal)) ??
                throw new InvalidOperationException($"No configured parent pool for FB payout batch {record.BatchKey}");
            var aux = pool.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>()?.AuxPow ??
                throw new InvalidOperationException($"Pool {pool.Id} has no configured FB AuxPoW wallet");
            if(!string.Equals(record.Coin, aux.Coin ?? "FB", StringComparison.Ordinal))
                throw new InvalidOperationException($"FB payout batch {record.BatchKey} has unexpected coin {record.Coin}");
            if(!Uri.TryCreate(aux.RpcUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException($"Pool {pool.Id} has an invalid FB RPC URL");
            return new(uri, aux.RpcUser, aux.RpcPassword, aux.RewardAddress,
                PayoutSideEffectIdentityPolicy.CreateDaemonId(aux.RpcUrl),
                $"Miningcore FB AuxPoW payout {record.BatchKey}", true);
        }

        var configuredPool = clusterConfig.Pools.SingleOrDefault(x =>
            string.Equals(x.Id, record.PoolId, StringComparison.Ordinal)) ??
            throw new InvalidOperationException($"No configured pool for payout batch {record.BatchKey}");
        if(!string.Equals(record.Coin, configuredPool.Template.Symbol, StringComparison.Ordinal))
            throw new InvalidOperationException($"Payout batch {record.BatchKey} has unexpected coin {record.Coin}");
        var payment = configuredPool.PaymentProcessing?.Extra
            .SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>() ?? new();
        if(payment.PayoutOutboxEnabled != true)
            throw new InvalidOperationException($"Pool {configuredPool.Id} does not enable the durable payout outbox");
        var endpoint = configuredPool.Daemons?.FirstOrDefault() ??
            throw new InvalidOperationException($"Pool {configuredPool.Id} has no configured payout daemon");
        var path = string.IsNullOrEmpty(endpoint.HttpPath) ? "/" : endpoint.HttpPath;
        var uriBuilder = new UriBuilder(endpoint.Ssl ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
            endpoint.Host, endpoint.Port, path);
        var identifier = !string.IsNullOrEmpty(clusterConfig.PaymentProcessing?.CoinbaseString)
            ? clusterConfig.PaymentProcessing.CoinbaseString.Trim()
            : "Miningcore";
        return new(uriBuilder.Uri, endpoint.User, endpoint.Password, configuredPool.Address,
            PayoutSideEffectIdentityPolicy.CreateDaemonId(configuredPool.Daemons),
            $"{identifier} Payment {record.BatchKey}", payment.MinersPayTxFees == true);
    }

    private async Task<JToken> RpcAsync(VerificationContext context, string method, object[] parameters,
        CancellationToken ct)
    {
        var payload = JsonConvert.SerializeObject(new
        {
            jsonrpc = "1.0",
            id = "miningcore-payout-reconcile",
            method,
            @params = parameters,
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, context.Uri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(
            $"{context.User}:{context.Password}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        var json = JObject.Parse(body);
        if(json["error"] is JToken error && error.Type != JTokenType.Null)
            throw new InvalidOperationException($"Wallet RPC {method} failed");
        return json["result"] ?? throw new InvalidOperationException($"Wallet RPC {method} returned no result");
    }

    private static bool IsCanonicalId(string value) => value?.Length == 64 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static long ToAtomicUnits(decimal value, string name)
    {
        const decimal atomicUnitsPerCoin = 100_000_000m;
        var scaled = value * atomicUnitsPerCoin;
        if(value < 0 || scaled != decimal.Truncate(scaled) || scaled > long.MaxValue)
            throw new InvalidOperationException($"{name} is not an exact non-negative 8-decimal amount");
        return checked((long) scaled);
    }

    private static string LengthPrefix(string value) =>
        $"{Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)}:{value}";

    private sealed record VerificationContext(Uri Uri, string User, string Password, string RewardAddress,
        string DaemonId, string ExpectedComment, bool SubtractFeesFromRecipients);
}
