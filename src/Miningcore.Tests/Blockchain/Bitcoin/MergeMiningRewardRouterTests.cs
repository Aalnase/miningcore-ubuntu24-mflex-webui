using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class MergeMiningRewardRouterTests
{
    private static Task<bool> Validate(string address, params string[] valid) =>
        Task.FromResult(Array.IndexOf(valid, address) >= 0);

    [Fact]
    public async Task Auto_PrefersFbAndRoutesParentToTreasury()
    {
        var parsed = MergeMiningLoginParser.Parse("fb-valid.rig", "x").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "mflex-treasury",
            (address, _) => Validate(address, "mflex-treasury"),
            (address, _) => Validate(address, "fb-valid"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Fb, result.Snapshot.Mode);
        Assert.Equal("fb-valid", result.Snapshot.FbAddress);
        Assert.Equal("mflex-treasury", result.Snapshot.ParentMflexAddress);
    }

    [Fact]
    public async Task Auto_FallsBackToLegacyParentAddress()
    {
        var parsed = MergeMiningLoginParser.Parse("mflex-legacy.rig", "x").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "mflex-treasury",
            (address, _) => Validate(address, "mflex-legacy", "mflex-treasury"),
            (_, _) => Task.FromResult(false), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.LegacyMflex, result.Snapshot.Mode);
        Assert.Null(result.Snapshot.FbAddress);
        Assert.Equal("mflex-legacy", result.Snapshot.ParentMflexAddress);
    }

    [Fact]
    public async Task Auto_AddressAcceptedByBothChains_PaysParentOnly()
    {
        // BTC addresses are also valid FB addresses: a plain login must behave like a normal
        // parent-chain pool (no silent FB-only routing that would send parent rewards to the treasury).
        var parsed = MergeMiningLoginParser.Parse("shared-address.rig", "x").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "parent-treasury",
            (address, _) => Validate(address, "shared-address", "parent-treasury"),
            (address, _) => Validate(address, "shared-address"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.LegacyMflex, result.Snapshot.Mode);
        Assert.Null(result.Snapshot.FbAddress);
        Assert.Equal("shared-address", result.Snapshot.ParentMflexAddress);
        Assert.False(FbPayoutPolicy.IsEligible(result.Snapshot));
    }

    [Fact]
    public async Task ParentDual_ValidatesLoginOnParentAndFbControlOnFb()
    {
        var calls = new List<string>();
        var parsed = MergeMiningLoginParser.Parse("dgb-user.rig", "fb=fb-user").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "parent-treasury",
            (address, _) => { calls.Add($"parent:{address}"); return Validate(address, "dgb-user", "parent-treasury"); },
            (address, _) => { calls.Add($"fb:{address}"); return Validate(address, "fb-user"); }, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Dual, result.Snapshot.Mode);
        Assert.Equal("fb-user", result.Snapshot.FbAddress);
        Assert.Equal("dgb-user", result.Snapshot.ParentMflexAddress);
        Assert.True(FbPayoutPolicy.IsEligible(result.Snapshot));
        Assert.Contains("parent:dgb-user", calls);
        Assert.Contains("fb:fb-user", calls);
        Assert.DoesNotContain("fb:dgb-user", calls);
    }

    [Fact]
    public async Task ParentDual_SameAddressOnBothChainsIsAllowed()
    {
        var parsed = MergeMiningLoginParser.Parse("bc1qsame.rig", "fb=bc1qsame").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "parent-treasury",
            (address, _) => Validate(address, "bc1qsame"), (address, _) => Validate(address, "bc1qsame"),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("bc1qsame", result.Snapshot.FbAddress);
        Assert.Equal("bc1qsame", result.Snapshot.ParentMflexAddress);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ParentDual_FailsClosedOnAnyInvalidAddress(bool parentValid, bool fbValid)
    {
        var parsed = MergeMiningLoginParser.Parse("parent-user.rig", "fb=fb-user").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "parent-treasury",
            (address, _) => Task.FromResult(address == "parent-treasury" || (parentValid && address == "parent-user")),
            (address, _) => Task.FromResult(fbValid && address == "fb-user"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public async Task ParentDual_FailsClosedWhenFeatureIsNotReady()
    {
        var parsed = MergeMiningLoginParser.Parse("parent-user.rig", "fb=fb-user").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, false, "parent-treasury",
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Success);
    }

    [Theory]
    [InlineData("mode=fb", "mflex-treasury")]
    [InlineData("mode=dual;mflex=mflex-user", "mflex-user")]
    [InlineData("mode=mflex;mflex=mflex-user", "mflex-user")]
    public async Task ExplicitModes_ValidateOnCorrectDaemonsAndChooseParent(string password, string expectedParent)
    {
        var calls = new List<string>();
        var parsed = MergeMiningLoginParser.Parse("fb-valid.rig", password).Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "mflex-treasury",
            (address, _) => { calls.Add($"parent:{address}"); return Validate(address, "mflex-treasury", "mflex-user"); },
            (address, _) => { calls.Add($"fb:{address}"); return Validate(address, "fb-valid"); }, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(expectedParent, result.Snapshot.ParentMflexAddress);
        Assert.Contains("fb:fb-valid", calls);
        Assert.Contains($"parent:{expectedParent}", calls);
    }

    [Fact]
    public async Task ExplicitMode_FailsClosedWhenFeatureIsNotReady()
    {
        var parsed = MergeMiningLoginParser.Parse("fb-valid.rig", "mode=fb").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, false, "mflex-treasury",
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task StrictFb_DoesNotFallBackToParent()
    {
        var parsed = MergeMiningLoginParser.Parse("mflex-valid.rig", "mode=fb").Options;

        var result = await MergeMiningRewardRouter.ResolveAsync(parsed, true, "mflex-treasury",
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(false), CancellationToken.None);

        Assert.False(result.Success);
    }
}
