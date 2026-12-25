using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NLog;

namespace Miningcore.Blockchain.Bitcoin;

// Best effort, single writer. No disk work or logging on the Stratum thread.
internal sealed class PersonalRecords(string directory) : IHostedService
{
    private record struct Entry(string Pool, string Miner, DateTime Utc, double Actual, double Network);
    private record Peak(DateTime Utc, double Actual, double Network, double Ratio);
    private record Snapshot(string Pool, Peak AllTime, Peak[] Daily);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly ILogger Log = LogManager.GetCurrentClassLogger();
    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(8192) { SingleReader = true });
    private readonly Dictionary<string, Snapshot> cache = new();
    private Task consumer;
    private long dropped;

    internal static void Register(IServiceCollection services, string path)
    {
        if(!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return;

        services.AddSingleton(new PersonalRecords(Path.TrimEndingDirectorySeparator(path)));
        services.AddHostedService(sp => sp.GetRequiredService<PersonalRecords>());
    }

    public Task StartAsync(CancellationToken ct)
    {
        consumer = Task.Run(ConsumeAsync);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        queue.Writer.TryComplete();
        await consumer.WaitAsync(ct);
    }

    internal void Accept(Share share)
    {
        if(string.IsNullOrWhiteSpace(share.PoolId) || string.IsNullOrWhiteSpace(share.Miner) ||
            share.PoolId.Contains('\0') || share.Miner.Contains('\0') || share.Created.Kind != DateTimeKind.Utc ||
            !double.IsFinite(share.ActualDifficulty) || share.ActualDifficulty <= 0 ||
            !double.IsFinite(share.NetworkDifficulty) || share.NetworkDifficulty <= 0 ||
            !double.IsFinite(share.ActualDifficulty / share.NetworkDifficulty))
            return;

        if(!queue.Writer.TryWrite(new Entry(share.PoolId, share.Miner, share.Created, share.ActualDifficulty, share.NetworkDifficulty)))
            Interlocked.Increment(ref dropped);
    }

    private async Task ConsumeAsync()
    {
        var nextWarning = DateTime.MinValue;
        await foreach(var entry in queue.Reader.ReadAllAsync())
        {
            try
            {
                Update(entry);
            }
            catch(Exception)
            {
                Interlocked.Increment(ref dropped);
            }

            if(Interlocked.Read(ref dropped) > 0 && DateTime.UtcNow >= nextWarning)
            {
                nextWarning = DateTime.UtcNow.AddMinutes(1);
                Log.Warn("Personal records incomplete: {0} samples lost", Interlocked.Exchange(ref dropped, 0));
            }
        }
    }

    private void RequirePrivateDirectory()
    {
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if(!OperatingSystem.IsLinux() || Path.GetFullPath(directory) != directory || File.GetUnixFileMode(directory) != ownerOnly)
            throw new IOException();

        for(var component = new DirectoryInfo(directory); component != null; component = component.Parent)
            if(component.LinkTarget != null)
                throw new IOException();
    }

    private void Update(Entry entry)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Pool + "\0" + entry.Miner)));
        var path = Path.Combine(directory, id + ".json");
        if(!cache.TryGetValue(id, out var previous))
        {
            RequirePrivateDirectory();
            if(cache.Count >= 8192)
                cache.Clear();
            if(new FileInfo(path).LinkTarget != null)
                throw new IOException();
            try
            {
                previous = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(path), Json) ?? throw new IOException();
                cache[id] = previous;
            }
            catch(FileNotFoundException)
            {
                // First observation for this pool/miner.
            }
        }

        var days = previous?.Daily ?? Array.Empty<Peak>();
        var date = entry.Utc.Date;
        if(days.Any(x => x.Utc.Date == date && x.Actual >= entry.Actual))
            return;

        var peak = new Peak(entry.Utc, entry.Actual, entry.Network, entry.Actual / entry.Network);
        var best = previous != null && previous.AllTime.Actual >= peak.Actual ? previous.AllTime : peak;
        var daily = days.Where(x => x.Utc.Date != date).Append(peak).OrderBy(x => x.Utc).TakeLast(30).ToArray();
        var snapshot = new Snapshot(entry.Pool, best, daily);
        RequirePrivateDirectory();
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        var output = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        try
        {
            using(output)
            {
                JsonSerializer.Serialize(output, snapshot, Json);
                output.Flush(true);
            }
            File.Move(temp, path, true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
        cache[id] = snapshot;
    }
}
