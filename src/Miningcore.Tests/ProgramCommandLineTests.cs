using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using Miningcore.Configuration;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests;

public class ProgramCommandLineTests
{
    [Fact]
    public void SerializeConfigForDump_RedactsTypedAndExtensionSecretsRecursively()
    {
        var config = new ClusterConfig
        {
            Persistence = new PersistenceConfig
            {
                Postgres = new PostgresConfig
                {
                    Host = "db.internal",
                    User = "db-user-secret",
                    Password = "db-password-secret",
                    TlsPassword = "tls-password-secret",
                },
            },
            Pools =
            [
                new PoolConfig
                {
                    Id = "fb",
                    Daemons =
                    [
                        new DaemonEndpointConfig
                        {
                            Host = "127.0.0.1",
                            User = "rpc-user-secret",
                            Password = "rpc-password-secret",
                            Extra = new Dictionary<string, object>
                            {
                                ["walletPassword"] = "wallet-password-secret",
                                ["nested"] = JObject.Parse("{\"apiToken\":\"api-token-secret\"}"),
                            },
                        },
                    ],
                },
            ],
        };

        var dump = Program.SerializeConfigForDump(config);

        Assert.Contains("db.internal", dump);
        Assert.DoesNotContain("db-user-secret", dump);
        Assert.DoesNotContain("db-password-secret", dump);
        Assert.DoesNotContain("tls-password-secret", dump);
        Assert.DoesNotContain("rpc-user-secret", dump);
        Assert.DoesNotContain("rpc-password-secret", dump);
        Assert.DoesNotContain("wallet-password-secret", dump);
        Assert.DoesNotContain("api-token-secret", dump);
        Assert.True(JToken.Parse(dump).SelectTokens("$..*")
            .Any(x => x.Type == JTokenType.String && x.Value<string>() == "[REDACTED]"));
    }

    [Fact]
    public async Task PayoutOutboxReconcile_WithoutConfig_ExitsNonZero()
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        startInfo.ArgumentList.Add("--payout-outbox-reconcile");
        startInfo.ArgumentList.Add("/tmp/nonexistent-reconciliation-request.json");

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);

        Assert.NotEqual(0, process.ExitCode);
    }

    [Fact]
    public async Task DumpConfig_ReadsConfigurationBeforeProducingRedactedOutput()
    {
        var repositoryRoot = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(Path.Combine(repositoryRoot, "examples", "multiflex_pool.json"));
        startInfo.ArgumentList.Add("--dumpconfig");

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(0, process.ExitCode);
        Assert.Contains("Current configuration as parsed", stdout);
        Assert.Contains("[REDACTED]", stdout);
        Assert.DoesNotContain("YOUR_RPC_USER", stdout);
        Assert.DoesNotContain("YOUR_RPC_PASSWORD", stdout);
        Assert.DoesNotContain("Object reference", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VersionFallbackUsesPinnedAssemblyInformationalVersion()
    {
        var repositoryRoot = FindRepositoryRoot();
        var program = File.ReadAllText(Path.Combine(repositoryRoot, "src", "Miningcore", "Program.cs"));

        Assert.Contains("AssemblyInformationalVersionAttribute", program, StringComparison.Ordinal);
        Assert.DoesNotContain("else\n            return \"unknown\";", program, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while(directory != null && !File.Exists(Path.Combine(directory.FullName, "examples", "multiflex_pool.json")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found");
    }
}
