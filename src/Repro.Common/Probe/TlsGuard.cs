using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;

namespace Repro.Common.Probe;

/// <summary>Plaintext (tls=false / ssl=false / no TLS option on mongodb://) is allowed only when every host is 127.0.0.1.</summary>
public static class TlsGuard
{
    public const string Loopback = "127.0.0.1";

    public static bool UsesTls(MongoUrl url) => url.UseTls || url.Scheme == ConnectionStringScheme.MongoDBPlusSrv;

    /// <exception cref="ArgumentException">TLS is off and a host is not 127.0.0.1.</exception>
    public static void Check(string connectionString)
    {
        var url = new MongoUrl(connectionString);
        if (UsesTls(url)) return;
        if (url.Servers.Any(s => s.Host != Loopback))
            throw new ArgumentException($"TLS is off in the connection string; plaintext is allowed only for {Loopback}.");
    }
}
