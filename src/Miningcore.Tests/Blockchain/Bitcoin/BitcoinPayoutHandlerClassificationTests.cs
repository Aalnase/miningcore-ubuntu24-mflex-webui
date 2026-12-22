using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using AutoMapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinPayoutHandlerClassificationTests
{
    [Fact]
    public async Task ClassifyBlocksAsync_MissingTransactionDetails_LeavesBlockUnchangedAndReturnsNoUpdate()
    {
        const string rpcResponse = "[{\"result\":{\"confirmations\":12,\"details\":null},\"error\":null,\"id\":\"1\"}]";
        var block = PendingBlock();

        var result = await ClassifyAsync(block, rpcResponse);

        Assert.Empty(result);
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.Equal(12.5m, block.Reward);
    }

    [Fact]
    public async Task ClassifyBlocksAsync_UnknownTransactionCategory_LeavesBlockUnchangedAndReturnsNoUpdate()
    {
        const string rpcResponse = "[{\"result\":{\"confirmations\":12,\"details\":[{\"category\":\"mystery\",\"amount\":3.5}]},\"error\":null,\"id\":\"1\"}]";
        var block = PendingBlock();

        var result = await ClassifyAsync(block, rpcResponse);

        Assert.Empty(result);
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.Equal(12.5m, block.Reward);
    }

    [Fact]
    public async Task ClassifyBlocksAsync_NonNotFoundRpcError_LeavesBlockUnchangedAndReturnsNoUpdate()
    {
        const string rpcResponse = "[{\"result\":null,\"error\":{\"code\":-32603,\"message\":\"internal error\"},\"id\":\"1\"}]";
        var block = PendingBlock();

        var result = await ClassifyAsync(block, rpcResponse);

        Assert.Empty(result);
        Assert.Equal(BlockStatus.Pending, block.Status);
        Assert.Equal(12.5m, block.Reward);
    }

    [Fact]
    public async Task ClassifyBlocksAsync_NotFoundRpcError_MarksBlockOrphaned()
    {
        const string rpcResponse = "[{\"result\":null,\"error\":{\"code\":-5,\"message\":\"not found\"},\"id\":\"1\"}]";
        var block = PendingBlock();

        var result = await ClassifyAsync(block, rpcResponse);

        Assert.Same(block, Assert.Single(result));
        Assert.Equal(BlockStatus.Orphaned, block.Status);
        Assert.Equal(0m, block.Reward);
    }

    [Fact]
    public async Task ClassifyBlocksAsync_OrphanTransactionCategory_MarksBlockOrphaned()
    {
        const string rpcResponse = "[{\"result\":{\"confirmations\":0,\"details\":[{\"category\":\"orphan\",\"amount\":253.55810338}]},\"error\":null,\"id\":\"1\"}]";
        var block = PendingBlock();

        var result = await ClassifyAsync(block, rpcResponse);

        Assert.Same(block, Assert.Single(result));
        Assert.Equal(BlockStatus.Orphaned, block.Status);
        Assert.Equal(0m, block.Reward);
    }

    private static Block PendingBlock() => new()
    {
        BlockHeight = 123,
        Status = BlockStatus.Pending,
        Reward = 12.5m,
        TransactionConfirmationData = "coinbase-tx",
    };

    private static async Task<Block[]> ClassifyAsync(Block block, string rpcResponse)
    {
        using var server = new SingleResponseHttpServer(rpcResponse);
        var builder = new ContainerBuilder();
        builder.RegisterInstance(new JsonSerializerSettings());
        using var container = builder.Build();

        var cf = Substitute.For<IConnectionFactory>();
        var outboxRepository = Substitute.For<IPayoutOutboxRepository>();
        var messageBus = Substitute.For<IMessageBus>();
        var handler = new BitcoinPayoutHandler(container,
            cf,
            Substitute.For<IMapper>(),
            Substitute.For<IShareRepository>(),
            Substitute.For<IBlockRepository>(),
            Substitute.For<IBalanceRepository>(),
            Substitute.For<IPaymentRepository>(),
            outboxRepository,
            Substitute.For<IMasterClock>(),
            messageBus);
        var poolConfig = new PoolConfig
        {
            Id = "btc-test",
            Template = new BitcoinTemplate
            {
                Family = CoinFamily.Bitcoin,
                Symbol = "BTC",
                CoinbaseMinConfimations = 100,
                ExplorerBlockLinks = new Dictionary<string, string>(),
            },
            Daemons =
            [
                new DaemonEndpointConfig
                {
                    Host = IPAddress.Loopback.ToString(),
                    Port = server.Port,
                },
            ],
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Extra = new Dictionary<string, object>
                {
                    ["payoutOutboxEnabled"] = true,
                },
            },
        };

        await handler.ConfigureAsync(new ClusterConfig(), poolConfig, CancellationToken.None);
        var result = await handler.ClassifyBlocksAsync(Substitute.For<IMiningPool>(), [block], CancellationToken.None);
        await server.Completion;
        return result;
    }

    private sealed class SingleResponseHttpServer : IDisposable
    {
        public SingleResponseHttpServer(string responseBody)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint) listener.LocalEndpoint).Port;
            Completion = RespondAsync(responseBody);
        }

        private readonly TcpListener listener;

        public int Port { get; }
        public Task Completion { get; }

        private async Task RespondAsync(string responseBody)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var headerBytes = new List<byte>();
            var tail = 0u;
            while((tail & 0xffffffff) != 0x0d0a0d0a)
            {
                var value = stream.ReadByte();
                if(value < 0)
                    throw new EndOfStreamException();
                headerBytes.Add((byte) value);
                tail = (tail << 8) | (byte) value;
            }

            var payload = Encoding.UTF8.GetBytes(responseBody);
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers);
            await stream.WriteAsync(payload);
        }

        public void Dispose() => listener.Stop();
    }
}
