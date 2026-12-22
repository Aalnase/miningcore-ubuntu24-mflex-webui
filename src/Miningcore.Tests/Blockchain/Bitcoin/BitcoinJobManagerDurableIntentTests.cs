using System;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinJobManagerDurableIntentTests
{
    [Fact]
    public async Task ParentRpc_IsSuppressed_WhenDurableIntentFails()
    {
        var parentRpcCalled = false;
        var prepareFailure = new InvalidOperationException("prepare failed");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BitcoinJobManager.ExecuteParentRpcAfterDurableIntentAsync(
                Task.FromException(prepareFailure),
                () =>
                {
                    parentRpcCalled = true;
                    return Task.FromResult(true);
                }));

        Assert.Same(prepareFailure, error);
        Assert.False(parentRpcCalled);
    }

    [Fact]
    public async Task ParentRpc_RunsOnlyAfterDurableIntentCompletes()
    {
        var intentCommitted = false;
        var prepare = Task.Run(() => intentCommitted = true);

        var result = await BitcoinJobManager.ExecuteParentRpcAfterDurableIntentAsync(
            prepare,
            () =>
            {
                Assert.True(intentCommitted);
                return Task.FromResult("accepted");
            });

        Assert.Equal("accepted", result);
    }
}
