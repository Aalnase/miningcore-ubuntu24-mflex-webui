using System;
using Miningcore.Blockchain.Bitcoin;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class MergeMiningLoginParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("x")]
    public void Parse_DefaultPassword_UsesAutoMode(string password)
    {
        var result = MergeMiningLoginParser.Parse("fb1qexample.worker-1", password);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Auto, result.Options.Mode);
        Assert.Equal("fb1qexample", result.Options.LoginAddress);
        Assert.Equal("worker-1", result.Options.Worker);
        Assert.Null(result.Options.MflexAddress);
    }

    [Theory]
    [InlineData("workerpass")]
    [InlineData("c=BTC")]
    [InlineData("c=BTC;foo=bar")]
    public void Parse_LegacyPasswordWithoutRoutingControlsRemainsCompatible(string password)
    {
        var result = MergeMiningLoginParser.Parse("fb1qexample.worker-1", password);

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Auto, result.Options.Mode);
    }

    [Fact]
    public void Parse_DualMode_PreservesMflexAddressAndDifficultyControls()
    {
        var result = MergeMiningLoginParser.Parse(
            "fb1qexample.rig",
            "mode=dual;mflex=mflex1qexample;d=524288");

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Dual, result.Options.Mode);
        Assert.Equal("mflex1qexample", result.Options.MflexAddress);
        Assert.Equal("d=524288", result.Options.DifficultyControl);
    }

    [Fact]
    public void Parse_DifficultyControlsMayAppearBeforePayoutControls()
    {
        var result = MergeMiningLoginParser.Parse(
            "fb1qexample.rig",
            "sd=524288;mflex=mflex1qexample;mode=dual");

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Dual, result.Options.Mode);
        Assert.Equal("sd=524288", result.Options.DifficultyControl);
    }

    [Theory]
    [InlineData("mode=dual")]
    [InlineData("mode=mflex")]
    public void Parse_MflexPayingModesRequireMflexAddress(string password)
    {
        var result = MergeMiningLoginParser.Parse("fb1qexample.rig", password);

        Assert.False(result.Success);
        Assert.Contains("mflex", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mode=unknown")]
    [InlineData("mode=fb;mode=dual;mflex=x")]
    [InlineData("mode=dual;mflex=a;mflex=b")]
    [InlineData("mode=fb;unexpected=value")]
    [InlineData("mode=fb;d=1;sd=2")]
    [InlineData("mode=fb;;d=1")]
    [InlineData("mode=fb;")]
    [InlineData("mode=fb;d=0")]
    [InlineData("mode=fb;d=-1")]
    [InlineData("mode=fb;d=NaN")]
    [InlineData("mode=fb;sd=Infinity")]
    [InlineData("mode=fb;sd=not-a-number")]
    public void Parse_RejectsAmbiguousUnknownOrInvalidControls(string password)
    {
        var result = MergeMiningLoginParser.Parse("fb1qexample.rig", password);

        Assert.False(result.Success);
    }

    [Fact]
    public void Parse_IsCaseInsensitiveForKeysAndMode()
    {
        var result = MergeMiningLoginParser.Parse(
            "fb1qexample.rig",
            "MODE=DUAL;MFLEX=mflex1qCaseSensitive;D=524288");

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.Dual, result.Options.Mode);
        Assert.Equal("mflex1qCaseSensitive", result.Options.MflexAddress);
        Assert.Equal("D=524288", result.Options.DifficultyControl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".worker")]
    public void Parse_RejectsMissingLoginAddress(string username)
    {
        var result = MergeMiningLoginParser.Parse(username, "x");

        Assert.False(result.Success);
    }

    [Fact]
    public void Parse_FbControl_UsesLoginAsParentAddressAndKeepsDifficulty()
    {
        var result = MergeMiningLoginParser.Parse("dgb1qparent.rig1", "fb=bc1qfbaddress;sd=12000");

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.ParentDual, result.Options.Mode);
        Assert.Equal("dgb1qparent", result.Options.LoginAddress);
        Assert.Equal("rig1", result.Options.Worker);
        Assert.Equal("bc1qfbaddress", result.Options.FbAddress);
        Assert.Null(result.Options.MflexAddress);
        Assert.Equal("sd=12000", result.Options.DifficultyControl);
    }

    [Fact]
    public void Parse_FbControl_IsCaseInsensitiveForKeyButKeepsAddressCase()
    {
        var result = MergeMiningLoginParser.Parse("RParent", "FB=3FbCaseSensitive");

        Assert.True(result.Success);
        Assert.Equal(MergeMiningPayoutMode.ParentDual, result.Options.Mode);
        Assert.Equal("3FbCaseSensitive", result.Options.FbAddress);
    }

    [Theory]
    [InlineData("fb=bc1qa;mode=dual")]
    [InlineData("mode=fb;fb=bc1qa")]
    [InlineData("fb=bc1qa;mflex=mflex1qb")]
    [InlineData("fb=bc1qa;fb=bc1qb")]
    [InlineData("fb=bc1qa;foo=bar")]
    [InlineData("fb=bc1qa;x")]
    [InlineData("fb=")]
    [InlineData("fb=bc1qa;d=1;sd=2")]
    public void Parse_FbControl_RejectsAmbiguousOrUnknownCombinations(string password)
    {
        var result = MergeMiningLoginParser.Parse("parent-address.rig", password);

        Assert.False(result.Success);
    }
}
