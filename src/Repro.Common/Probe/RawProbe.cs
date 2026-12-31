using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using DnsClient;
using DnsClient.Protocol;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Logging;

namespace Repro.Common.Probe;

/// <summary>Result of one raw probe. FailedPhase is null on success.</summary>
public sealed record RawProbeResult(PhaseTimings Timings, string? FailedPhase, Exception? Error, string ConnId, int Port, bool FoundDocument);

/// <summary>
/// Opens ONE connection the way the driver does and times each phase separately:
/// DNS (SRV + A, no client cache) -> TCP connect -> TLS handshake -> hello -> SASL (SCRAM-SHA-256) -> first query.
/// Shows where a stall happens, including phases before server auth that server metrics cannot see (H4).
/// </summary>
public sealed class RawProbe
{
    public static readonly string[] Phases = ["DNS", "TCP", "TLS", "hello", "SASL", "first query"];

    private readonly string _host;
    private readonly int _port;
    private readonly bool _isSrv;
    private readonly string _user;
    private readonly string _password;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _socketTimeout;
    private readonly bool _tls;

    /// <summary>Close with RST (linger 0) instead of FIN: the client keeps no TIME_WAIT entry, so high new-connection rates to one
    /// host:port aren't limited by the client's ephemeral ports (~16k ports / 240 s TIME_WAIT = ~68 connections/s sustained).</summary>
    public bool AbortiveClose { get; init; }

    /// <summary>Resolve each host's A record once per probe instance (drivers keep resolved addresses; per-probe lookups
    /// overloaded the client resolver at ~1,200/s per VM). TLS still validates the host name.</summary>
    public bool CacheAddresses { get; init; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IPAddress[]> _addrCache = new(StringComparer.OrdinalIgnoreCase);

    public RawProbe(string connectionString, TimeSpan? connectTimeout = null, TimeSpan? socketTimeout = null)
    {
        var url = new MongoUrl(connectionString);
        _isSrv = url.Scheme == MongoDB.Driver.Core.Configuration.ConnectionStringScheme.MongoDBPlusSrv;
        _host = url.Server.Host;
        _port = url.Server.Port;
        _user = url.Username ?? throw new ArgumentException("Connection string has no user.");
        _password = url.Password ?? throw new ArgumentException("Connection string has no password.");
        // Plaintext only when the connection string says tls=false explicitly and the host is 127.0.0.1 (local validation).
        _tls = !(url.UseTls == false && (connectionString.Contains("tls=false", StringComparison.OrdinalIgnoreCase) || connectionString.Contains("ssl=false", StringComparison.OrdinalIgnoreCase)));
        if (!_tls) TlsGuard.Check(connectionString);
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(30);
        _socketTimeout = socketTimeout ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>Resolves the SRV record once (non-SRV: host:port from the URL). Pass the result as <c>endpoint</c> to skip SRV per probe.</summary>
    public async Task<DnsEndPoint> ResolveEndpointAsync(CancellationToken ct = default)
    {
        if (!_isSrv) return new DnsEndPoint(_host, _port);
        var lookup = new LookupClient(new LookupClientOptions { UseCache = false, Timeout = _connectTimeout, Retries = 2 });
        var srv = await lookup.QueryAsync($"_mongodb._tcp.{_host}", QueryType.SRV, cancellationToken: ct).ConfigureAwait(false);
        var rec = srv.Answers.SrvRecords().OrderBy(r => r.Priority).FirstOrDefault() ?? throw new InvalidOperationException("No SRV record.");
        return new DnsEndPoint(rec.Target.Value.TrimEnd('.'), rec.Port);
    }

    /// <param name="endpoint">Connect to this host:port instead of the connection string's (e.g. the current replica-set primary).</param>
    /// <param name="hold">Called after a successful first query, before the connection is closed (keeps it open while it runs).</param>
    /// <param name="onOpened">Called with the phase timings right after the first query, before <paramref name="hold"/>.</param>
    public async Task<RawProbeResult> RunAsync(string database, string collection, string reqId, CancellationToken ct = default,
        DnsEndPoint? endpoint = null, Func<Stream, CancellationToken, Task>? hold = null, Action<PhaseTimings>? onOpened = null)
    {
        double? dns = null, tcp = null, tls = null, hello = null, sasl = null, query = null;
        var total = Stopwatch.StartNew();
        var sw = new Stopwatch();
        var phase = "DNS";
        var connId = "raw:-";
        var port = 0;
        var found = false;
        Socket? socket = null;
        Stream? ssl = null;

        try
        {
            // DNS: SRV (if +srv) then A, both without client-side caching.
            sw.Restart();
            string target;
            using (var cts = Timeout(_connectTimeout, ct))
            {
                if (endpoint is not null) { target = endpoint.Host; port = endpoint.Port; }
                else if (_isSrv)
                {
                    var lookup = new LookupClient(new LookupClientOptions { UseCache = false, Timeout = _connectTimeout, Retries = 0 });
                    var srv = await lookup.QueryAsync($"_mongodb._tcp.{_host}", QueryType.SRV, cancellationToken: cts.Token).ConfigureAwait(false);
                    var rec = srv.Answers.SrvRecords().OrderBy(r => r.Priority).FirstOrDefault()
                              ?? throw new InvalidOperationException("No SRV record.");
                    target = rec.Target.Value.TrimEnd('.');
                    port = rec.Port;
                }
                else { target = _host; port = _port; }
            }
            IPAddress[] addrs;
            if (CacheAddresses && _addrCache.TryGetValue(target, out var cached)) addrs = cached;
            else
            {
                using (var cts = Timeout(_connectTimeout, ct))
                    addrs = await Dns.GetHostAddressesAsync(target, AddressFamily.InterNetwork, cts.Token).ConfigureAwait(false);
                if (CacheAddresses && addrs.Length > 0) _addrCache[target] = addrs;
            }
            if (addrs.Length == 0) throw new InvalidOperationException("No A record.");
            dns = sw.Elapsed.TotalMilliseconds;

            // TCP
            phase = "TCP";
            sw.Restart();
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using (var cts = Timeout(_connectTimeout, ct))
                await socket.ConnectAsync(addrs[0], port, cts.Token).ConfigureAwait(false);
            tcp = sw.Elapsed.TotalMilliseconds;
            connId = $"raw:{((IPEndPoint)socket.LocalEndPoint!).Port}";

            // TLS
            phase = "TLS";
            sw.Restart();
            if (_tls)
            {
                var s = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
                ssl = s;
                using (var cts = Timeout(_connectTimeout, ct))
                    await s.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target }, cts.Token).ConfigureAwait(false);
                tls = sw.Elapsed.TotalMilliseconds;
            }
            else ssl = new NetworkStream(socket, ownsSocket: true);

            // hello
            phase = "hello";
            sw.Restart();
            using (var cts = Timeout(_socketTimeout, ct))
            {
                var r = await OpMsg.RoundTripAsync(ssl, new BsonDocument
                {
                    { "hello", 1 },
                    { "client", new BsonDocument { { "application", new BsonDocument("name", "repro-rawprobe") }, { "driver", new BsonDocument { { "name", "repro-rawprobe" }, { "version", "1" } } }, { "os", new BsonDocument("type", "Windows") } } },
                    { "$db", "admin" },
                }, cts.Token).ConfigureAwait(false);
                EnsureOk(r, "hello");
            }
            hello = sw.Elapsed.TotalMilliseconds;

            // SASL (SCRAM-SHA-256)
            phase = "SASL";
            sw.Restart();
            using (var cts = Timeout(_socketTimeout, ct))
                await AuthenticateAsync(ssl, cts.Token).ConfigureAwait(false);
            sasl = sw.Elapsed.TotalMilliseconds;

            // first query
            phase = "first query";
            sw.Restart();
            using (var cts = Timeout(_socketTimeout, ct))
            {
                var r = await OpMsg.RoundTripAsync(ssl, new BsonDocument
                {
                    { "find", collection },
                    { "filter", new BsonDocument("ReqId", reqId) },
                    { "projection", new BsonDocument { { "_id", 0 }, { "ReqId", 1 } } },
                    { "limit", 1 },
                    { "singleBatch", true },
                    { "$db", database },
                }, cts.Token).ConfigureAwait(false);
                EnsureOk(r, "find");
                found = r["cursor"]["firstBatch"].AsBsonArray.Count > 0;
            }
            query = sw.Elapsed.TotalMilliseconds;
            total.Stop();
            onOpened?.Invoke(new PhaseTimings(dns, tcp, tls, hello, sasl, query, total.Elapsed.TotalMilliseconds));
            if (hold is not null)
            {
                phase = "hold";
                await hold(ssl, ct).ConfigureAwait(false);
            }
            return new RawProbeResult(new PhaseTimings(dns, tcp, tls, hello, sasl, query, total.Elapsed.TotalMilliseconds), null, null, connId, port, found);
        }
        catch (Exception ex)
        {
            total.Stop();
            var failedMs = sw.Elapsed.TotalMilliseconds;
            // Record how long the failing phase ran before it failed.
            switch (phase)
            {
                case "DNS": dns = failedMs; break;
                case "TCP": tcp = failedMs; break;
                case "TLS": tls = failedMs; break;
                case "hello": hello = failedMs; break;
                case "SASL": sasl = failedMs; break;
                case "hold": break;
                default: query = failedMs; break;
            }
            var err = ex is OperationCanceledException && !ct.IsCancellationRequested ? new TimeoutException($"{phase} timed out after {failedMs:0} ms.", ex) : ex;
            return new RawProbeResult(new PhaseTimings(dns, tcp, tls, hello, sasl, query, total.Elapsed.TotalMilliseconds), phase, err, connId, port, found);
        }
        finally
        {
            // Close(0) sends RST (no TIME_WAIT); LingerState alone is not applied by Dispose.
            if (AbortiveClose && socket is not null) { try { socket.Close(0); } catch { } }
            try { ssl?.Dispose(); } catch { }
            try { socket?.Dispose(); } catch { }
        }
    }

    /// <summary>SCRAM-SHA-256 iteration count announced by the server in the last authentication (0 = none yet). The client runs PBKDF2 with it once per new authenticator.</summary>
    public int ScramIterations { get; private set; }

    private async Task AuthenticateAsync(Stream s, CancellationToken ct)
    {
        var nonce = Scram.NewNonce();
        var bare = Scram.ClientFirstBare(_user, nonce);
        var start = await OpMsg.RoundTripAsync(s, new BsonDocument
        {
            { "saslStart", 1 },
            { "mechanism", "SCRAM-SHA-256" },
            { "payload", new BsonBinaryData(Encoding.UTF8.GetBytes("n,," + bare)) },
            { "autoAuthorize", 1 },
            { "options", new BsonDocument("skipEmptyExchange", true) },
            { "$db", "admin" },
        }, ct).ConfigureAwait(false);
        EnsureOk(start, "saslStart");

        var serverFirst = Encoding.UTF8.GetString(start["payload"].AsBsonBinaryData.Bytes);
        if (Scram.Parse(serverFirst).TryGetValue("i", out var iter) && int.TryParse(iter, out var n)) ScramIterations = n;
        var (clientFinal, expectedSig) = Scram.ClientFinal(bare, serverFirst, _password, nonce);
        var conversationId = start["conversationId"];

        var cont = await OpMsg.RoundTripAsync(s, new BsonDocument
        {
            { "saslContinue", 1 },
            { "conversationId", conversationId },
            { "payload", new BsonBinaryData(Encoding.UTF8.GetBytes(clientFinal)) },
            { "$db", "admin" },
        }, ct).ConfigureAwait(false);
        EnsureOk(cont, "saslContinue");

        var serverFinal = Scram.Parse(Encoding.UTF8.GetString(cont["payload"].AsBsonBinaryData.Bytes));
        if (!serverFinal.TryGetValue("v", out var v) || v != expectedSig) throw new InvalidOperationException("SCRAM: server signature mismatch.");

        while (!cont.GetValue("done", false).ToBoolean())
        {
            cont = await OpMsg.RoundTripAsync(s, new BsonDocument
            {
                { "saslContinue", 1 },
                { "conversationId", conversationId },
                { "payload", new BsonBinaryData([]) },
                { "$db", "admin" },
            }, ct).ConfigureAwait(false);
            EnsureOk(cont, "saslContinue");
        }
    }

    private static void EnsureOk(BsonDocument r, string what)
    {
        if (r.GetValue("ok", 0).ToDouble() != 1.0)
            throw new MongoProbeCommandException(what, r.GetValue("code", 0).ToInt32(), Scrub.Text(r.GetValue("errmsg", "").ToString()) ?? "");
    }

    private static CancellationTokenSource Timeout(TimeSpan t, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(t);
        return cts;
    }
}

public sealed class MongoProbeCommandException(string command, int code, string errmsg)
    : Exception($"{command} failed: code {code}: {errmsg}")
{
    public int Code { get; } = code;
}
