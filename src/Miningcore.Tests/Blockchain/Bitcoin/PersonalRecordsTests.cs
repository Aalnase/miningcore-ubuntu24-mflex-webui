using System;
using System.IO;
using System.Linq;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Text.Json;
using System.Threading.Tasks;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class PersonalRecordsTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(dir, true);

    private static Share Sample(int day, double actual, string pool = "alpha", string miner = "private-miner") => new()
    {
        PoolId = pool, Miner = miner, Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day),
        Difficulty = 777, ActualDifficulty = actual, NetworkDifficulty = 100, Worker = "sensitive-worker",
    };

    [Fact]
    public async Task RejectsMissingMeasurementAndInvalidValuesWithoutFallingBackToCredit()
    {
        await Record(Sample(0, 0), Sample(0, -1), Sample(0, double.NaN), Sample(0, double.PositiveInfinity),
            Sample(0, 5, miner: ""), Sample(0, 5, pool: ""), Sample(0, 5, miner: "bad\0key"),
            new Share { PoolId = "a", Miner = "b", Created = DateTime.UtcNow, ActualDifficulty = 5, NetworkDifficulty = -1 });
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task RefusesSharedOrSymlinkDirectory()
    {
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);
        var link = Directory.CreateSymbolicLink(Path.Combine(dir, "link"), sub);
        File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var recorder = new PersonalRecords(link.FullName);
        await recorder.StartAsync(default);
        recorder.Accept(Sample(0, 4));
        await recorder.StopAsync(default);
        Assert.Empty(Directory.GetFiles(sub));
        File.SetUnixFileMode(dir, File.GetUnixFileMode(dir) | UnixFileMode.GroupRead);
        await Record(Sample(0, 3));
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task OptInResolvesOneHostedWriterForAllPools()
    {
        var services = new ServiceCollection();
        PersonalRecords.Register(services, null);
        PersonalRecords.Register(services, "relative");
        Assert.Empty(services);
        PersonalRecords.Register(services, dir);
        var builder = new ContainerBuilder();
        builder.Populate(services);
        using var container = builder.Build();
        var service = container.Resolve<IHostedService>();
        var writer = container.Resolve<PersonalRecords>();
        Assert.Same(service, writer);
        await service.StartAsync(default);
        writer.Accept(Sample(0, 300));
        for(var day = 1; day <= 31; day++)
            writer.Accept(Sample(day, day));
        writer.Accept(Sample(1, 2, pool: "beta"));
        writer.Accept(Sample(1, 3, miner: "Private-miner"));
        await service.StopAsync(default);
        var snapshots = Directory.GetFiles(dir).Select(x => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(x))).ToArray();
        Assert.Equal(3, snapshots.Length);
        var record = Assert.Single(snapshots.Where(x => x.GetProperty("daily").GetArrayLength() == 30));
        Assert.Equal(300, record.GetProperty("allTime").GetProperty("actual").GetDouble());
        Assert.Equal(2, record.GetProperty("daily")[0].GetProperty("actual").GetDouble());
    }

    [Fact]
    public async Task RejectsSymlinkInParentPath()
    {
        var parent = Directory.CreateDirectory(Path.Combine(dir, "real"));
        var target = Directory.CreateDirectory(Path.Combine(parent.FullName, "records"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var alias = Directory.CreateSymbolicLink(Path.Combine(dir, "alias"), parent.FullName);
        var recorder = new PersonalRecords(Path.Combine(alias.FullName, "records"));
        await recorder.StartAsync(default);
        recorder.Accept(Sample(0, 42));
        await recorder.StopAsync(default);
        Assert.Empty(target.GetFiles());
    }

    private async Task Record(params Share[] shares)
    {
        var recorder = new PersonalRecords(dir);
        await recorder.StartAsync(default);
        foreach(var share in shares)
            recorder.Accept(share);
        await recorder.StopAsync(default);
    }

    [Fact]
    public async Task StoresOnlyActualMaximaAcrossRestartAndLateArrivals()
    {
        await Record(Sample(0, 40), Sample(0, 11), Sample(1, 10));
        await Record(Sample(1, 20), Sample(0, 30));
        var file = Assert.Single(Directory.GetFiles(dir));
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("private-miner", text + file);
        Assert.DoesNotContain("sensitive-worker", text);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        var data = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(40, data.GetProperty("allTime").GetProperty("actual").GetDouble());
        var days = data.GetProperty("daily");
        Assert.Equal(2, days.GetArrayLength());
        Assert.Equal(40, days[0].GetProperty("actual").GetDouble());
        Assert.Equal(20, days[1].GetProperty("actual").GetDouble());
        Assert.Equal(0.2, days[1].GetProperty("ratio").GetDouble());
    }
}
