using System.Text.Json;
using AutoMapper;
using Miningcore.Api.Responses;
using Miningcore.Configuration;
using Xunit;

namespace Miningcore.Tests.Api;

public class PoolEndpointSanitizationTests
{
    [Fact]
    public void PublicPoolEndpoint_DoesNotExposeCertificatePathOrPassword()
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile(new AutoMapperProfile()),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).CreateMapper();
        var source = new PoolConfig
        {
            Id = "digibyte",
            Coin = "digibyte-sha256",
            Ports = new()
            {
                [4133] = new PoolEndpoint
                {
                    Name = "normal-tls",
                    Difficulty = 2428,
                    Tls = true,
                    TlsPfxFile = "/secret/path/stratum.pfx",
                    TlsPfxPassword = "super-secret",
                    VarDiff = new VarDiffConfig { MinDiff = 16, TargetTime = 10.43, RetargetTime = 90, VariancePercent = 15 },
                },
            },
        };

        var result = mapper.Map<PoolInfo>(source);
        var json = JsonSerializer.Serialize(result);

        Assert.True(result.Ports[4133].Tls);
        Assert.DoesNotContain("super-secret", json);
        Assert.DoesNotContain("/secret/path", json);
        Assert.DoesNotContain("tlsPfxPassword", json);
        Assert.DoesNotContain("tlsPfxFile", json);
    }
}
