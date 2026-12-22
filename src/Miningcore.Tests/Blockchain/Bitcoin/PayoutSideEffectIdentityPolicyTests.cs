using System;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class PayoutSideEffectIdentityPolicyTests
{
    [Fact]
    public void CreateDaemonId_BindsExactWalletPath()
    {
        var first = Endpoint("/wallet/poolwallet");
        var second = Endpoint("/wallet/other");

        Assert.NotEqual(PayoutSideEffectIdentityPolicy.CreateDaemonId([first]),
            PayoutSideEffectIdentityPolicy.CreateDaemonId([second]));
    }

    [Fact]
    public void CreateDaemonId_RejectsMultipleWalletDaemons()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PayoutSideEffectIdentityPolicy.CreateDaemonId([Endpoint("/wallet/a"), Endpoint("/wallet/b")]));
    }

    [Fact]
    public void Create_BindsNetworkDaemonAndWalletOwnershipAnchor()
    {
        var daemon = PayoutSideEffectIdentityPolicy.CreateDaemonId([Endpoint("/wallet/poolwallet")]);
        var first = PayoutSideEffectIdentityPolicy.Create(new string('1', 64), daemon, "reward-address",
            Address(new string('a', 64)), Wallet());
        var changedNetwork = PayoutSideEffectIdentityPolicy.Create(new string('2', 64), daemon, "reward-address",
            Address(new string('a', 64)), Wallet());
        var changedWallet = PayoutSideEffectIdentityPolicy.Create(new string('1', 64), daemon, "reward-address",
            Address(new string('b', 64)), Wallet());

        Assert.NotEqual(first.NetworkId, changedNetwork.NetworkId);
        Assert.NotEqual(first.WalletId, changedWallet.WalletId);
    }

    [Fact]
    public void Create_MatchesProductionInventoryWalletIdentityVector()
    {
        var identity = PayoutSideEffectIdentityPolicy.Create(new string('1', 64), new string('2', 64),
            "reward", new AddressInfo
            {
                Address = "reward", ScriptPubKey = "aa", Descriptor = "d", IsMine = true,
                IsWatchOnly = false,
            }, Wallet());

        Assert.Equal("0b15dcb2c5d0f9e621a51a693e9e1efd3e5cd8e9846194e32a3cfcc1f04ff2b1",
            identity.WalletId);
    }

    [Fact]
    public void Create_RejectsWalletThatDoesNotOwnRewardAddress()
    {
        var info = Address(new string('a', 64));
        info.IsMine = false;

        Assert.Throws<InvalidOperationException>(() => PayoutSideEffectIdentityPolicy.Create(
            new string('1', 64), new string('2', 64), "reward-address", info, Wallet()));
    }

    [Fact]
    public void Create_AcceptsOwnedLegacyAddressWithoutDescriptorWhenWalletContextIsAuthenticated()
    {
        var info = Address(new string('a', 64));
        info.Descriptor = null;

        var identity = PayoutSideEffectIdentityPolicy.Create(
            new string('1', 64), new string('2', 64), "reward-address", info, Wallet());

        Assert.Equal(64, identity.WalletId.Length);
    }

    [Fact]
    public void CreateFromLegacyValidateAddress_AcceptsOwnedAddressAndLegacyWalletContext()
    {
        var wallet = new BitcoinWalletInfo { WalletName = "poolwallet" };
        var address = new ValidateAddressResponse
        {
            IsValid = true,
            Address = "reward-address",
            ScriptPubKey = new string('a', 64),
            IsMine = true,
            IsWatchOnly = false,
        };

        var identity = PayoutSideEffectIdentityPolicy.CreateFromLegacyValidateAddress(
            new string('1', 64), new string('2', 64), "reward-address", address, wallet);

        Assert.Equal(64, identity.WalletId.Length);
    }

    [Fact]
    public void CreateFromLegacyValidateAddress_RejectsAddressNotOwnedByWallet()
    {
        var address = new ValidateAddressResponse
        {
            IsValid = true,
            Address = "reward-address",
            ScriptPubKey = new string('a', 64),
            IsMine = false,
        };

        Assert.Throws<InvalidOperationException>(() =>
            PayoutSideEffectIdentityPolicy.CreateFromLegacyValidateAddress(
                new string('1', 64), new string('2', 64), "reward-address", address,
                new BitcoinWalletInfo { WalletName = "poolwallet" }));
    }

    [Fact]
    public void Create_RejectsWalletWithoutPrivateKeys()
    {
        var wallet = Wallet();
        wallet.PrivateKeysEnabled = false;

        Assert.Throws<InvalidOperationException>(() => PayoutSideEffectIdentityPolicy.Create(
            new string('1', 64), new string('2', 64), "reward-address", Address(new string('a', 64)), wallet));
    }

    [Fact]
    public void Create_BindsLoadedWalletContext()
    {
        var first = PayoutSideEffectIdentityPolicy.Create(new string('1', 64), new string('2', 64),
            "reward-address", Address(new string('a', 64)), Wallet());
        var changed = Wallet();
        changed.WalletName = "other";
        var second = PayoutSideEffectIdentityPolicy.Create(new string('1', 64), new string('2', 64),
            "reward-address", Address(new string('a', 64)), changed);

        Assert.NotEqual(first.WalletId, second.WalletId);
    }

    [Theory]
    [InlineData("configured-address-padding")]
    [InlineData("rpc-address-padding")]
    [InlineData("script-uppercase")]
    [InlineData("descriptor-padding")]
    [InlineData("seed-uppercase")]
    [InlineData("fingerprint-uppercase")]
    public void Create_RejectsNonCanonicalWalletIdentityMaterial(string mutation)
    {
        var expectedAddress = "reward-address";
        var info = Address(new string('a', 64));

        switch(mutation)
        {
            case "configured-address-padding":
                expectedAddress = " reward-address";
                break;
            case "rpc-address-padding":
                info.Address = "reward-address ";
                break;
            case "script-uppercase":
                info.ScriptPubKey = new string('A', 64);
                break;
            case "descriptor-padding":
                info.Descriptor = $" {info.Descriptor}";
                break;
            case "seed-uppercase":
                info.HdSeedId = new string('A', 64);
                break;
            case "fingerprint-uppercase":
                info.HdMasterFingerprint = "AAAAAAAA";
                break;
            default:
                throw new InvalidOperationException("Unknown test mutation");
        }

        Assert.Throws<InvalidOperationException>(() => PayoutSideEffectIdentityPolicy.Create(
            new string('1', 64), new string('2', 64), expectedAddress, info, Wallet()));
    }

    private static DaemonEndpointConfig Endpoint(string path) => new()
    {
        Host = "127.0.0.1",
        Port = 26015,
        HttpPath = path,
    };

    private static BitcoinWalletInfo Wallet() => new()
    {
        WalletName = "poolwallet",
        Format = "bdb",
        Descriptors = false,
        PrivateKeysEnabled = true,
    };

    private static AddressInfo Address(string script) => new()
    {
        Address = "reward-address",
        ScriptPubKey = script,
        Descriptor = $"wpkh([{script[..8]}]{script})#identity",
        HdMasterFingerprint = script[..8],
        IsMine = true,
        IsWatchOnly = false,
    };
}
