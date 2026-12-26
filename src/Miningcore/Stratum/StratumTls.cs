using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NLog;

namespace Miningcore.Stratum;

// One source per PFX, shared across listeners. Never perform file or chain work on accept.
internal sealed class StratumTls : IDisposable
{
    private static readonly ILogger Logger = LogManager.GetCurrentClassLogger();
    private readonly string path;
    private readonly string password;
    private readonly X509Certificate2 testRoot;
    private readonly Timer timer;
    private readonly object gate = new();
    private byte[] digest;
    private SslStreamCertificateContext current;
    private bool failed;

    internal StratumTls(string path, string password, X509Certificate2 testRoot = null, TimeSpan? interval = null)
    {
        this.path = path;
        this.password = password;
        this.testRoot = testRoot;
        Load();
        var period = interval ?? TimeSpan.FromSeconds(15);
        timer = new Timer(_ => Refresh(), null, period, period);
    }

    internal SslStreamCertificateContext Current => Volatile.Read(ref current);

    internal bool Refresh()
    {
        lock(gate)
        {
            try
            {
                Load();
                failed = false;
                return true;
            }
            catch(Exception ex)
            {
                if(!failed)
                    Logger.Error("Stratum certificate reload rejected ({0}); keeping previous context", ex.GetType().Name);
                failed = true;
                return false;
            }
        }
    }

    private void Load()
    {
        var data = File.ReadAllBytes(path);
        var hash = SHA256.HashData(data);
        if(digest != null && hash.SequenceEqual(digest))
            return;

        var bundle = X509CertificateLoader.LoadPkcs12Collection(data, password, X509KeyStorageFlags.EphemeralKeySet);
        var leaf = bundle.Cast<X509Certificate2>().Single(x => x.HasPrivateKey);
        bundle.Remove(leaf);
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.DisableCertificateDownloads = true;
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        policy.ExtraStore.AddRange(bundle);
        if(testRoot != null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(testRoot);
        }
        if(!chain.Build(leaf))
            throw new CryptographicException("Invalid offline Stratum chain");

        var san = leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
        if(san == null)
            throw new CryptographicException("Missing Stratum subject alternative names");

        var names = san.EnumerateDnsNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addresses = san.EnumerateIPAddresses().ToHashSet();
        if(names.Count == 0 && addresses.Count == 0)
            throw new CryptographicException("Missing Stratum DNS or IP identity");

        if(current != null)
        {
            var previous = current.TargetCertificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            if(!names.SetEquals(previous.EnumerateDnsNames()) || !addresses.SetEquals(previous.EnumerateIPAddresses()))
                throw new CryptographicException("Stratum DNS or IP identities changed");
        }

        var next = SslStreamCertificateContext.Create(leaf, bundle, offline: true);
        // A handshake may still hold the old context. Let the runtime retire it.
        Volatile.Write(ref current, next);
        digest = hash;
        Logger.Info("Stratum TLS context loaded offline; valid until {0:u}", leaf.NotAfter.ToUniversalTime());
    }

    public void Dispose() => timer.Dispose();
}
