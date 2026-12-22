using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinPayoutOutboxBroadcastVerifierRpcTests
{
    [Fact]
    public async Task VerifyAsync_AuthenticatesFbWalletIdentityCommentOutputsAndFee()
    {
        var port = FreePort();
        var rpcUrl = $"http://127.0.0.1:{port}/";
        const string user = "rpc-user";
        const string password = "rpc-password";
        const string rewardAddress = "reward-address";
        var networkId = new string('1', 64);
        var txId = new string('a', 64);
        var batchKey = new string('b', 64);
        var addressInfo = new AddressInfo
        {
            Address = rewardAddress,
            ScriptPubKey = "51",
            IsMine = true,
            IsWatchOnly = false,
            Descriptor = "addr(reward-address)#checksum",
        };
        var walletInfo = new BitcoinWalletInfo
        {
            WalletName = "fb-wallet",
            Format = "sqlite",
            Descriptors = true,
            PrivateKeysEnabled = true,
        };
        var identity = PayoutSideEffectIdentityPolicy.Create(networkId,
            PayoutSideEffectIdentityPolicy.CreateDaemonId(rpcUrl), rewardAddress,
            addressInfo, walletInfo);
        var aux = new AuxPowConfig
        {
            Enabled = true,
            Coin = "FB",
            RpcUrl = rpcUrl,
            RpcUser = user,
            RpcPassword = password,
            RewardAddress = rewardAddress,
            FbFirstPayouts = new FbFirstPayoutConfig { Enabled = true },
        };
        var cluster = new ClusterConfig
        {
            Pools =
            [
                new PoolConfig
                {
                    Id = "pool",
                    Extra = new Dictionary<string, object>
                    {
                        ["auxPow"] = JObject.FromObject(aux),
                    },
                },
            ],
        };
        var updated = DateTime.UtcNow;
        var record = new PayoutOutboxRecord(batchKey, "source", "pool:fb", "FB",
            [new PayoutOutboxOutput("miner", 1m)], identity, PayoutOutboxStatus.Unknown,
            null, updated.AddMinutes(-1), updated)
        {
            Reservations = [new("miner", 1m, updated.AddMinutes(-2))],
            PaymentGeneration = new string('e', 64),
        };

        using var listener = new HttpListener();
        listener.Prefixes.Add(rpcUrl);
        listener.Start();
        var server = ServeAsync(listener, user, password, networkId, rewardAddress,
            addressInfo, walletInfo, txId, batchKey);
        var verifier = new BitcoinPayoutOutboxBroadcastVerifier(cluster);

        var proof = await verifier.VerifyAsync(record, txId, CancellationToken.None);
        await server;

        Assert.Matches("^wallet-rpc-v1:[0-9a-f]{64}$", proof);
    }

    private static async Task ServeAsync(HttpListener listener, string user, string password,
        string networkId, string rewardAddress, AddressInfo addressInfo,
        BitcoinWalletInfo walletInfo, string txId, string batchKey)
    {
        var expectedAuth = "Basic " + Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{user}:{password}"));
        for(var i = 0; i < 4; i++)
        {
            var context = await listener.GetContextAsync();
            Assert.Equal(expectedAuth, context.Request.Headers["Authorization"]);
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var request = JObject.Parse(await reader.ReadToEndAsync());
            var method = request.Value<string>("method");
            object result = method switch
            {
                "getblockhash" => networkId,
                "getaddressinfo" => addressInfo,
                "getwalletinfo" => walletInfo,
                "gettransaction" => new
                {
                    txid = txId,
                    comment = $"Miningcore FB AuxPoW payout {batchKey}",
                    confirmations = 0,
                    trusted = true,
                    abandoned = false,
                    walletconflicts = Array.Empty<string>(),
                    fee = -0.0001m,
                    details = new[] { new { address = "miner", category = "send", amount = -0.9999m } },
                },
                _ => throw new InvalidOperationException($"Unexpected RPC method {method}"),
            };
            var response = JsonConvert.SerializeObject(new { result, error = (object)null, id = "test" });
            var bytes = Encoding.UTF8.GetBytes(response);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
        listener.Stop();
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint) listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
