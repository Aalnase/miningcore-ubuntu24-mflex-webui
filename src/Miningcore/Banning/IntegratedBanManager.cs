using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Banning;

public class IntegratedBanManager : IBanManager
{
    private static readonly IMemoryCache cache = new MemoryCache(new MemoryCacheOptions
    {
        ExpirationScanFrequency = TimeSpan.FromSeconds(10)
    });

    #region Implementation of IBanManager

    public bool IsBanned(IPAddress address)
    {
        var result = cache.Get(address.ToString());
        return result != null;
    }

    public void Ban(IPAddress address, TimeSpan duration)
    {
        Contract.RequiresNonNull(address);
        Contract.Requires<ArgumentException>(duration.TotalMilliseconds > 0);

        // Dual-mode listeners report the local IPv4 probe as ::ffff:127.0.0.1.
        var peer = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if(peer.Equals(IPAddress.Loopback) || peer.Equals(IPAddress.IPv6Loopback))
            return;

        cache.Set(address.ToString(), string.Empty, duration);
    }

    #endregion
}
