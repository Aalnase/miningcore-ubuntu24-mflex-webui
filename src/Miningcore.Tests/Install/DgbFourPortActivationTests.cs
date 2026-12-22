using System;
using System.IO;
using Xunit;

namespace Miningcore.Tests.Install;

public class DgbFourPortActivationTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string Activator = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "activate-dgb-four-port-pilot.sh"));
    private static readonly string WebUiTransformer = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "transform-go-pool-four-port-webui.py"));

    [Fact]
    public void ActivationWaitsForEveryStratumListenerBeforeRunningSmokeTests()
    {
        var readinessStart = Activator.IndexOf("for _ in $(seq 1 60); do", StringComparison.Ordinal);
        var smokeStart = Activator.IndexOf("profile=$(curl", readinessStart, StringComparison.Ordinal);

        Assert.True(readinessStart >= 0 && smokeStart > readinessStart);
        var readiness = Activator[readinessStart..smokeStart];

        Assert.Contains("curl -fsS http://127.0.0.1:4000/api/health-check", readiness,
            StringComparison.Ordinal);
        Assert.Contains("for port in \"${PORTS[@]}\"", readiness, StringComparison.Ordinal);
        Assert.Contains("all_ports_ready", readiness, StringComparison.Ordinal);
        Assert.Contains("systemctl is-active --quiet miningcore && (( all_ports_ready ))", readiness,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublicWebsiteProbeDoesNotCombineCurlWithQuietGrepUnderPipefail()
    {
        Assert.DoesNotContain("curl -fsS https://$DOMAIN/ | grep -q", Activator,
            StringComparison.Ordinal);
        Assert.Contains("public_page=$(curl -fsS https://$DOMAIN/)", Activator,
            StringComparison.Ordinal);
        Assert.Contains("grep -q 'go-pool-four-port-dgb-pilot-v1' <<<\"$public_page\"", Activator,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NginxCandidateProtocolsAreCheckedSemanticallyBeforeActivation()
    {
        var mutation = Activator.IndexOf("activated=1", StringComparison.Ordinal);
        var candidateCheck = Activator.IndexOf("tls_protocols \"$NGINX_CANDIDATE\"",
            StringComparison.Ordinal);

        Assert.True(candidateCheck >= 0 && candidateCheck < mutation);
        Assert.Contains("cut -d'#' -f1", Activator, StringComparison.Ordinal);
        Assert.Contains("tls_protocols /etc/nginx/nginx.conf", Activator, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiGeneratorConsumesThePublishedMiningProfileDtoShape()
    {
        Assert.Contains("(e.connectionClass||e.class)===klass", WebUiTransformer,
            StringComparison.Ordinal);
        Assert.Contains("(profile.publicHost||profile.host)", WebUiTransformer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("e.connectionClass===klass", WebUiTransformer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RentalPresetUsesHighEndReferenceRateAndNeverEmitsBelowListenerMinimum()
    {
        Assert.Contains("device==='rental'", WebUiTransformer, StringComparison.Ordinal);
        Assert.Contains("$('genHashrate').value='100'", WebUiTransformer, StringComparison.Ordinal);
        Assert.Contains("Math.max(Number(endpoint.minDiff||1)", WebUiTransformer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiGeneratorUsesAFullWidthAlignedControlStack()
    {
        Assert.Contains(".settingsGenerator>.genForm{display:block}", WebUiTransformer,
            StringComparison.Ordinal);
        Assert.Contains(".settingsGenerator>.genForm>.genGrid{grid-template-columns:repeat(2,minmax(0,1fr))}",
            WebUiTransformer, StringComparison.Ordinal);
        Assert.Contains(".transportModes{grid-template-columns:repeat(2,minmax(0,1fr))}", WebUiTransformer,
            StringComparison.Ordinal);
        Assert.Contains("@media(max-width:640px){.settingsGenerator>.genForm>.genGrid{grid-template-columns:1fr}}",
            WebUiTransformer, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while(current != null)
        {
            if(File.Exists(Path.Combine(current.FullName, "contrib", "install",
                   "activate-dgb-four-port-pilot.sh")))
                return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root");
    }
}
