using System;
using System.Linq;
using System.Net;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class AuxPowRecoveryPolicyTests
{
    private static readonly string DaemonId = new('d', 64);
    private static readonly string ParentNetworkId = new('b', 64);
    private static readonly string ParentDaemonId = new('c', 64);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void UsesDurableLedger_RequiresAuxPowEnabled(bool auxPowEnabled,
        bool expected)
    {
        Assert.Equal(expected, AuxPowRecoveryPolicy.UsesDurableLedger(auxPowEnabled));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, null, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void IsRpcStartupProbeReady_RequiresTemplateAndDefinitiveNotFound(
        bool hasTemplate, bool? known, bool expected)
    {
        Assert.Equal(expected, AuxPowRecoveryPolicy.IsRpcStartupProbeReady(hasTemplate, known));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(0, 1, false)]
    [InlineData(2, 1, false)]
    public void IsTemplateChainIdValid_RequiresPositiveExactConfiguredIdentity(int templateChainId,
        int configuredChainId, bool expected)
    {
        Assert.Equal(expected, AuxPowRecoveryPolicy.IsTemplateChainIdValid(templateChainId, configuredChainId));
    }

    [Fact]
    public void NormalizeDaemonId_CanonicalizesEndpointWithoutPersistingCredentials()
    {
        var canonical = AuxPowRecoveryPolicy.NormalizeDaemonId("HTTP://Example.COM:80/");

        Assert.Equal(canonical, AuxPowRecoveryPolicy.NormalizeDaemonId("http://example.com"));
        Assert.NotEqual(canonical, AuxPowRecoveryPolicy.NormalizeDaemonId("http://example.com:8336"));
        Assert.Equal(64, canonical.Length);
        Assert.Throws<InvalidOperationException>(() =>
            AuxPowRecoveryPolicy.NormalizeDaemonId("http://user:password@example.com"));
        Assert.Throws<InvalidOperationException>(() =>
            AuxPowRecoveryPolicy.NormalizeDaemonId("http://example.com?token=secret"));
    }

    [Fact]
    public void CreateCandidate_GenericAuxPowUsesNonPayoutRoutingSnapshot()
    {
        var candidate = AuxPowRecoveryPolicy.CreateCandidate("bch-nmc", ParentNetworkId, ParentDaemonId, "NMC", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, null, false,
            DateTime.UtcNow);

        Assert.Equal(MergeMiningPayoutMode.UnroutedAuxPow, candidate.RewardSnapshot.Mode);
        Assert.Null(candidate.RewardSnapshot.FbAddress);
        Assert.Null(candidate.RewardSnapshot.ParentMflexAddress);
        Assert.Equal("aux-block", candidate.BlockHash);
        Assert.Equal("nmc", candidate.AuxiliaryChain);
        Assert.Equal(1, candidate.AuxiliaryChainId);
        Assert.Equal(64, candidate.AuxPowPayloadHash.Length);
    }

    [Fact]
    public void CreateCandidate_FbRoutingWithoutMinerSnapshotFailsClosed()
    {
        Assert.Throws<InvalidOperationException>(() => AuxPowRecoveryPolicy.CreateCandidate(
            "mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), DaemonId, "aux-block", "parent-block", "aux-payload",
            5000000000, null, true, DateTime.UtcNow));
    }

    [Fact]
    public void OperationKey_BindsChainValueAndRewardSnapshot()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-address");
        var original = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, snapshot, true, DateTime.UtcNow);
        var otherChain = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "NMC", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, snapshot, true, DateTime.UtcNow);
        var otherChainId = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 2, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, snapshot, true, DateTime.UtcNow);
        var otherValue = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 4999999999, snapshot, true, DateTime.UtcNow);
        var otherReward = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000,
            snapshot with { FbAddress = "other-fb-address" }, true, DateTime.UtcNow);

        Assert.Equal(4, new[] { otherChain, otherChainId, otherValue, otherReward }
            .Count(candidate => candidate.OperationKey != original.OperationKey));
    }

    [Fact]
    public void OperationKey_BindsChildNetworkGenesisIdentity()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-address");
        var original = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, snapshot, true, DateTime.UtcNow);
        var repointed = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('b', 64), DaemonId, "aux-block",
            "parent-block", "aux-payload", 5000000000, snapshot, true, DateTime.UtcNow);

        Assert.NotEqual(original.OperationKey, repointed.OperationKey);
        Assert.Equal(new string('a', 64), original.AuxiliaryNetworkId);
    }

    [Fact]
    public void OperationKey_BindsChildDaemonIdentity()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-address");
        var original = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64),
            new string('d', 64), "aux-block", "parent-block", "aux-payload", 5000000000,
            snapshot, true, DateTime.UtcNow);
        var repointed = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64),
            new string('e', 64), "aux-block", "parent-block", "aux-payload", 5000000000,
            snapshot, true, DateTime.UtcNow);

        Assert.NotEqual(original.OperationKey, repointed.OperationKey);
        Assert.Equal(new string('d', 64), original.AuxiliaryDaemonId);
    }

    [Fact]
    public void OperationKey_BindsParentNetworkAndDaemonIdentity()
    {
        var snapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-address");
        var original = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, ParentDaemonId,
            "FB", 1, new string('a', 64), DaemonId, "aux-block", "parent-block", "aux-payload",
            5000000000, snapshot, true, DateTime.UtcNow);
        var otherNetwork = AuxPowRecoveryPolicy.CreateCandidate("mflex", new string('e', 64), ParentDaemonId,
            "FB", 1, new string('a', 64), DaemonId, "aux-block", "parent-block", "aux-payload",
            5000000000, snapshot, true, DateTime.UtcNow);
        var otherDaemon = AuxPowRecoveryPolicy.CreateCandidate("mflex", ParentNetworkId, new string('f', 64),
            "FB", 1, new string('a', 64), DaemonId, "aux-block", "parent-block", "aux-payload",
            5000000000, snapshot, true, DateTime.UtcNow);

        Assert.NotEqual(original.OperationKey, otherNetwork.OperationKey);
        Assert.NotEqual(original.OperationKey, otherDaemon.OperationKey);
    }

    [Fact]
    public void CreateDaemonSetId_IsOrderIndependentAndEndpointBound()
    {
        var original = AuxPowRecoveryPolicy.CreateDaemonSetId(new[]
            { "http://parent-a.example:8332", "https://parent-b.example:8332/rpc" });
        var reordered = AuxPowRecoveryPolicy.CreateDaemonSetId(new[]
            { "https://parent-b.example:8332/rpc", "http://parent-a.example:8332" });
        var repointed = AuxPowRecoveryPolicy.CreateDaemonSetId(new[]
            { "http://parent-a.example:8332", "https://parent-c.example:8332/rpc" });

        Assert.Equal(original, reordered);
        Assert.NotEqual(original, repointed);
    }

    [Fact]
    public void CreateCandidate_MissingChildNetworkIdentityFailsClosed()
    {
        Assert.Throws<InvalidOperationException>(() => AuxPowRecoveryPolicy.CreateCandidate(
            "mflex", ParentNetworkId, ParentDaemonId, "FB", 1, null, DaemonId, "aux-block", "parent-block", "aux-payload",
            5000000000, new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb", "mflex"), true,
            DateTime.UtcNow));
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ")]
    public void NormalizeNetworkId_RejectsNonCanonicalCryptographicIdentity(string value)
    {
        Assert.Throws<InvalidOperationException>(() => AuxPowRecoveryPolicy.NormalizeNetworkId(value));
    }

    [Theory]
    [InlineData("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC")]
    [InlineData(" cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc ")]
    public void NormalizeIdentityHash_RejectsNonCanonicalCryptographicIdentity(string value)
    {
        Assert.Throws<InvalidOperationException>(() =>
            AuxPowRecoveryPolicy.NormalizeIdentityHash(value, "test"));
    }

    [Theory]
    [InlineData("DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD")]
    [InlineData(" dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd")]
    [InlineData("dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd ")]
    public void CreateCandidate_RejectsNonCanonicalChildDaemonIdentity(string daemonId)
    {
        Assert.Throws<InvalidOperationException>(() => AuxPowRecoveryPolicy.CreateCandidate(
            "mflex", ParentNetworkId, ParentDaemonId, "FB", 1, new string('a', 64), daemonId,
            "aux-block", "parent-block", "aux-payload", 5000000000,
            new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb", "mflex"), true, DateTime.UtcNow));
    }

    [Fact]
    public void ParseBlockKnownResponse_Http500WithRpcNotFound_ReturnsFalse()
    {
        const string json = "{\"result\":null,\"error\":{\"code\":-5,\"message\":\"Block not found\"},\"id\":1}";

        Assert.False(AuxPowRecoveryPolicy.ParseBlockKnownResponse(HttpStatusCode.InternalServerError, json));
    }

    [Fact]
    public void ParseBlockKnownResponse_Http500WithAmbiguousRpcError_ReturnsNull()
    {
        const string json = "{\"result\":null,\"error\":{\"code\":-28,\"message\":\"Loading block index\"},\"id\":1}";

        Assert.Null(AuxPowRecoveryPolicy.ParseBlockKnownResponse(HttpStatusCode.InternalServerError, json));
    }

    [Fact]
    public void ParseBlockKnownResponse_SuccessWithResult_ReturnsTrue()
    {
        const string json = "{\"result\":\"header\",\"error\":null,\"id\":1}";

        Assert.True(AuxPowRecoveryPolicy.ParseBlockKnownResponse(HttpStatusCode.OK, json));
    }

    [Fact]
    public void ParseBlockKnownResponse_HttpFailureWithResult_RemainsUnknown()
    {
        const string json = "{\"result\":\"header\",\"error\":null,\"id\":1}";

        Assert.Null(AuxPowRecoveryPolicy.ParseBlockKnownResponse(HttpStatusCode.InternalServerError, json));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.BadGateway, "not-json")]
    public void ParseBlockKnownResponse_MalformedOrEmpty_ReturnsNull(HttpStatusCode statusCode,
        string body)
    {
        Assert.Null(AuxPowRecoveryPolicy.ParseBlockKnownResponse(statusCode, body));
    }
}
