using System;
using System.IO;
using Xunit;

namespace Miningcore.Tests.Install;

public class ActiveSha256FourPortRolloutTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Fact]
    public void BuilderUsesAlgorithmScopedFactorAndPreservesPoolSpecificNormalTcpPorts()
    {
        var builder = Read("build-active-sha256-four-port-config.py");

        Assert.Contains("SHA256D", builder, StringComparison.Ordinal);
        Assert.Contains("BitcoinConstants", builder, StringComparison.Ordinal);
        Assert.Contains("'hypercoin': (3533, 3532, 3534, 3535)", builder, StringComparison.Ordinal);
        Assert.Contains("'litecoincash': (4233, 4232, 4234, 4235)", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("DGB_POOL_ID", builder, StringComparison.Ordinal);
        Assert.Contains("difficulty_factor = round", builder, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderLeavesDgbAndMergedMiningConfigurationOutsidePortsAndProfileUntouched()
    {
        var builder = Read("build-active-sha256-four-port-config.py");

        Assert.Contains("deepcopy", builder, StringComparison.Ordinal);
        Assert.Contains("assert_only_expected_changes", builder, StringComparison.Ordinal);
        Assert.Contains("digibyte", builder, StringComparison.Ordinal);
        Assert.Contains("auxes", builder, StringComparison.Ordinal);
        Assert.Contains("paymentProcessing", builder, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivatorIsTransactionalAndChecksEveryPoolAndListenerBeforeMutation()
    {
        var activator = Read("activate-active-sha256-four-port-rollout.sh");
        var mutation = activator.IndexOf("activated=1", StringComparison.Ordinal);

        Assert.True(mutation > 0);
        Assert.True(activator.IndexOf("cmp -s /etc/miningcore/config.json", StringComparison.Ordinal) < mutation);
        Assert.True(activator.IndexOf("PRECHECK_ONLY", StringComparison.Ordinal) < mutation);
        Assert.Contains("trap 'rollback_and_exit $?' ERR", activator, StringComparison.Ordinal);
        Assert.Contains("trap 'rollback_and_exit 130' INT", activator, StringComparison.Ordinal);
        Assert.Contains("trap 'rollback_and_exit 143' TERM", activator, StringComparison.Ordinal);
        Assert.Contains("for pool in \"${POOLS[@]}\"", activator, StringComparison.Ordinal);
        Assert.Contains("for port in \"${PORTS[@]}\"", activator, StringComparison.Ordinal);
        Assert.Contains("fresh-share", activator, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActivatorSmokeTestsTcpTlsAndAllDifficultyModesWithoutValidShareSubmission()
    {
        var activator = Read("activate-active-sha256-four-port-rollout.sh");

        Assert.Contains("'x'", activator, StringComparison.Ordinal);
        Assert.Contains("'sd=", activator, StringComparison.Ordinal);
        Assert.Contains("'d=", activator, StringComparison.Ordinal);
        Assert.Contains("TLSv1.2", activator, StringComparison.Ordinal);
        Assert.Contains("TLSv1.3", activator, StringComparison.Ordinal);
        Assert.Contains("invalid-share=rejected", activator, StringComparison.Ordinal);
        Assert.DoesNotContain("share=accepted", activator, StringComparison.Ordinal);
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", name));

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while(current != null)
        {
            if(Directory.Exists(Path.Combine(current.FullName, "contrib", "install")))
                return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root");
    }
}
