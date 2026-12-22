using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Miningcore.Api.Middlewares;
using Xunit;

namespace Miningcore.Tests.Api;

public class IPAccessWhitelistMiddlewareTests
{
    [Theory]
    [InlineData("/api/admin")]
    [InlineData("/API/ADMIN")]
    [InlineData("/Api/Admin/payout")]
    public async Task ProtectedLocationsMatchCaseInsensitively(string path)
    {
        var nextCalled = false;
        var middleware = new IPAccessWhitelistMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, ["/api/admin"], [IPAddress.Loopback], true);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");

        await middleware.Invoke(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task ProtectedLocationRequiresACompletePathSegment()
    {
        var nextCalled = false;
        var middleware = new IPAccessWhitelistMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, ["/api/admin"], [IPAddress.Loopback], true);
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/administrator";
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");

        await middleware.Invoke(context);

        Assert.True(nextCalled);
    }
}