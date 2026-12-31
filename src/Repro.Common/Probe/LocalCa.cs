using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using MongoDB.Driver;

namespace Repro.Common.Probe;

/// <summary>
/// Local profiling only: REPRO_LOCAL_CA_FILE (PEM) is trusted as the ONLY root, and only when every host is 127.0.0.1.
/// Chain and host name are still fully validated (no "allow invalid certificates"); revocation is not checked (a local CA has none).
/// </summary>
public static class LocalCa
{
    public const string EnvVar = "REPRO_LOCAL_CA_FILE";

    public static RemoteCertificateValidationCallback? For(MongoUrl url)
    {
        var file = Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(file)) return null;
        if (url.Servers.Any(s => s.Host != TlsGuard.Loopback))
            throw new ArgumentException($"{EnvVar} is allowed only when every host is {TlsGuard.Loopback}.");
        var root = X509Certificate2.CreateFromPem(File.ReadAllText(file));
        return (_, cert, _, errors) =>
        {
            if (cert is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0 || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(cert as X509Certificate2 ?? new X509Certificate2(cert));
        };
    }
}
