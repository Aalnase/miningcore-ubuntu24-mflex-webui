using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Stratum;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class StratumTlsTests
{
    [Theory]
    [InlineData("pool.example", "pool.example extra.example", false)]
    [InlineData("pool.example extra.example", "pool.example", false)]
    [InlineData("pool.example 192.0.2.1", "pool.example", false)]
    [InlineData("pool.example", "pool.example 2001:db8::1", false)]
    [InlineData("pool.example", "", false)]
    [InlineData("pool.example 192.0.2.1 extra.example", "EXTRA.example POOL.example 192.0.2.1", true)]
    [InlineData("2001:db8::1", "2001:db8::1", true)]
    public void ReloadRequiresSameIdentitiesAndAllowsRollback(string original, string replacement, bool accepted)
    {
        var path = Path.GetTempFileName();
        try
        {
            using var rootKey = ECDsa.Create();
            var now = DateTimeOffset.UtcNow;
            var authority = new CertificateRequest("CN=Test Root", rootKey, HashAlgorithmName.SHA256);
            authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var root = authority.CreateSelfSigned(now.AddDays(-2), now.AddDays(90));
            byte[] Issue(string identities)
            {
                using var key = ECDsa.Create();
                var req = new CertificateRequest("CN=pool.example", key, HashAlgorithmName.SHA256);
                if(identities.Length > 0)
                {
                    var san = new SubjectAlternativeNameBuilder();
                    foreach(var identity in identities.Split(' '))
                    {
                        if(IPAddress.TryParse(identity, out var address))
                            san.AddIpAddress(address);
                        else
                            san.AddDnsName(identity);
                    }
                    req.CertificateExtensions.Add(san.Build());
                }
                using var leaf = req.Create(root, now.AddHours(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
                using var certificate = leaf.CopyWithPrivateKey(key);
                return certificate.Export(X509ContentType.Pfx, "fixture");
            }

            var first = Issue(original);
            if(replacement.Length == 0)
            {
                File.WriteAllBytes(path, Issue(replacement));
                Assert.Throws<CryptographicException>(() => new StratumTls(path, "fixture", root));
            }

            File.WriteAllBytes(path, first);
            using var source = new StratumTls(path, "fixture", root, Timeout.InfiniteTimeSpan);
            var initial = source.Current;
            File.WriteAllBytes(path, Issue(replacement));
            Assert.Equal(accepted, source.Refresh());
            if(accepted)
                Assert.NotSame(initial, source.Current);
            else
                Assert.Same(initial, source.Current);

            File.WriteAllBytes(path, first);
            Assert.True(source.Refresh());
            Assert.Equal(initial.TargetCertificate.Thumbprint, source.Current.TargetCertificate.Thumbprint);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(SslProtocols.Tls12)]
    [InlineData(SslProtocols.Tls13)]
    public async Task RenewWithoutDisconnect(SslProtocols protocol)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "server.pfx");
            using var rootKey = ECDsa.Create();
            var now = DateTimeOffset.UtcNow;
            var authority = new CertificateRequest("CN=Test Root", rootKey, HashAlgorithmName.SHA256);
            authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var root = authority.CreateSelfSigned(now.AddDays(-2), now.AddDays(90));
            using var intermediateKey = ECDsa.Create();
            var ca = new CertificateRequest("CN=Test Intermediate", intermediateKey, HashAlgorithmName.SHA256);
            ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var intermediate = ca.Create(root, now.AddDays(-1), now.AddDays(60), RandomNumberGenerator.GetBytes(16));
            using var issuer = intermediate.CopyWithPrivateKey(intermediateKey);
            string Issue(string host, int expiry)
            {
                using var key = ECDsa.Create();
                var req = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(host);
                req.CertificateExtensions.Add(san.Build());
                using var leaf = req.Create(issuer, now.AddHours(-2), now.AddHours(expiry), RandomNumberGenerator.GetBytes(16));
                using var certificate = leaf.CopyWithPrivateKey(key);
                File.WriteAllBytes(path + ".new", new X509Certificate2Collection(certificate) { intermediate }
                    .Export(X509ContentType.Pfx, "fixture"));
                File.Move(path + ".new", path, true);
                return certificate.Thumbprint;
            }

            const string host = "pool.example";
            var first = Issue(host, 48);
            using var source = new StratumTls(path, "fixture", root, TimeSpan.FromMilliseconds(100));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var ct = timeout.Token;
            async Task<(SslStream server, SslStream client)> Connect(string expected)
            {
                var socket = new TcpClient();
                await socket.ConnectAsync((IPEndPoint) listener.LocalEndpoint, ct);
                var peer = await listener.AcceptTcpClientAsync(ct);
                var server = new SslStream(peer.GetStream());
                var client = new SslStream(socket.GetStream());
                var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
                    DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
                policy.CustomTrustStore.Add(root);
                await Task.WhenAll(server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                    ServerCertificateContext = source.Current, EnabledSslProtocols = protocol }, ct),
                    client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                        TargetHost = host, CertificateChainPolicy = policy, AllowTlsResume = false }, ct));
                Assert.Equal(expected, client.RemoteCertificate.GetCertHashString());
                return (server, client);
            }

            var initial = source.Current;
            var (oldServer, oldClient) = await Connect(first);
            using var keepServer = oldServer;
            using var keepClient = oldClient;
            File.WriteAllBytes(path, new byte[] { 1, 2 });
            Assert.False(source.Refresh());
            Issue("other.example", 72);
            Assert.False(source.Refresh());
            Issue(host, -1);
            Assert.False(source.Refresh());
            Assert.Same(initial, source.Current);
            var next = Issue(host, 96);
            while(source.Current.TargetCertificate.Thumbprint != next)
                await Task.Delay(50, ct);
            var (newServer, newClient) = await Connect(next);
            using var disposeServer = newServer;
            using var disposeClient = newClient;
            await oldClient.WriteAsync(new byte[] { 42 }, ct);
            var data = new byte[1];
            await oldServer.ReadExactlyAsync(data, ct);
            Assert.Equal(42, data[0]);
            Assert.Equal(first, oldClient.RemoteCertificate.GetCertHashString());
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
