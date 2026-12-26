using System;
using System.Net;
using System.Threading;
using Autofac;
using Miningcore.Banning;
using Miningcore.Configuration;
using Xunit;

namespace Miningcore.Tests.Banning;

public class IntegratedBanManagerTests : TestBase
{
    private static readonly IPAddress address = IPAddress.Parse("192.168.1.1");

    [Fact]
    public void Ban_Valid_Address()
    {
        var manager = ModuleInitializer.Container.ResolveKeyed<IBanManager>(BanManagerKind.Integrated);

        Assert.False(manager.IsBanned(address));
        manager.Ban(address, TimeSpan.FromSeconds(1));
        Assert.True(manager.IsBanned(address));

        // let it expire
        Thread.Sleep(TimeSpan.FromSeconds(2));
        Assert.False(manager.IsBanned(address));
    }

    [Fact]
    public void Throw_Invalid_Duration()
    {
        var manager = ModuleInitializer.Container.ResolveKeyed<IBanManager>(BanManagerKind.Integrated);

        Assert.ThrowsAny<ArgumentException>(() => manager.Ban(address, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:192.0.2.5", true)]
    [InlineData("::ffff:127.0.0.2", true)]
    [InlineData("2001:db8::1", true)]
    public void Ban_Only_Exempts_Exact_Localhost(string ip, bool expected)
    {
        var manager = new IntegratedBanManager();
        var peer = IPAddress.Parse(ip);
        manager.Ban(peer, TimeSpan.FromSeconds(1));
        Assert.Equal(expected, new IntegratedBanManager().IsBanned(peer));
    }
}
