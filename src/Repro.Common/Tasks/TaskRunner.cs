using System.Collections.Concurrent;
using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Driver;
using Repro.Common.Logging;

namespace Repro.Common.Tasks;

public sealed class TaskOptions
{
    /// <summary>Simulated duration of EACH of the 2 calculations.</summary>
    public TimeSpan CalcDuration { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>H1: dispose the per-task MongoClient at the end (false = leak it like a suspected customer path).</summary>
    public bool Dispose { get; init; } = true;
    /// <summary>Log every operation (task.findOne / task.update). Failures are always logged.</summary>
    public bool LogOperations { get; init; } = true;
    /// <summary>
    /// true  = every task's MongoClient has IDENTICAL settings, so the driver's ClusterRegistry returns ONE shared
    ///         cluster/pool (like new MongoClient(sameConnectionString) in a long-lived process).
    /// false = settings differ per client (here: a per-client event subscriber), so every client gets its own cluster.
    /// Note (driver 3.11.1): MongoClient.Dispose() does not dispose the registry cluster (DefaultClusterSource.Return is
    /// a no-op), so with distinct settings every cluster and its sockets live until the process exits.
    /// </summary>
    public bool SharedClusterKey { get; init; } = true;
}

public sealed record TaskResult(bool Ok, string? FailedPhase, Exception? Error, double TotalMs, double? FindOneMs, string? ConnId);

/// <summary>
/// Common task (README section 6): new MongoClient -> calc_input FindOne(ReqId) -> calculation 1 ->
/// calc_output update -> calculation 2 -> calc_output update -> optional Dispose. Both calculations share
/// the client (MaxConnectionPoolSize=1 -> the same connection).
/// </summary>
public sealed class TaskRunner
{
    private static long _clientNo;
    private static long _created;
    private static long _disposed;

    public static long LiveClients => Interlocked.Read(ref _created) - Interlocked.Read(ref _disposed);

    private readonly string _conn;
    private readonly ClientProfile _profile;
    private readonly ReproLog _log;
    private readonly DriverEventLogger _drv;
    private readonly TaskOptions _opt;
    private readonly ConcurrentDictionary<int, string> _clientConn = new();
    private readonly Action<MongoDB.Driver.Core.Configuration.ClusterBuilder> _sharedConfigurator;

    public TaskRunner(string connectionString, ClientProfile profile, ReproLog log, DriverEventLogger drv, TaskOptions opt)
    {
        _conn = connectionString;
        _profile = profile;
        _log = log;
        _drv = drv;
        _opt = opt;
        _drv.ConnectionOpened += (clientNo, connId, _) => _clientConn[clientNo] = connId;
        // One delegate instance for all clients keeps the ClusterKey identical (shared cluster).
        _sharedConfigurator = _drv.Configure(0, "shared");
    }

    public static int NextClientNo() => (int)Interlocked.Increment(ref _clientNo);

    public MongoClient NewClient(int clientNo, string? taskId = null)
    {
        var client = new MongoClient(_profile.BuildSettings(_conn, _opt.SharedClusterKey ? _sharedConfigurator : _drv.Configure(clientNo, taskId)));
        Interlocked.Increment(ref _created);
        return client;
    }

    public static void DisposeClient(MongoClient c)
    {
        c.Dispose();
        Interlocked.Increment(ref _disposed);
    }

    public async Task<TaskResult> RunAsync(string taskId, string variant, string reqId, CancellationToken ct)
    {
        var clientNo = NextClientNo();
        var total = Stopwatch.StartNew();
        var sw = new Stopwatch();
        string phase = "connect";
        double? findMs = null;
        MongoClient? client = null;
        var pipeline = _profile.BuildRetryPipeline((attempt, ex) =>
            _log.Event(new ReproEvent { Phase = "task.retry", TaskId = taskId, ReqId = reqId, Ok = false, ExType = ex?.GetType().Name, InnerExType = ex is null ? null : ReproEvent.Innermost(ex)?.GetType().Name, Message = Scrub.Text(ex?.Message), Extra = new Dictionary<string, object?> { ["attempt"] = attempt, ["phase"] = phase } }));

        try
        {
            client = NewClient(clientNo, taskId);
            var db = client.GetDatabase(Names.Database);
            var input = db.GetCollection<BsonDocument>(Names.Input(variant));
            var output = db.GetCollection<BsonDocument>(Names.Output(variant));
            var filter = new BsonDocument("ReqId", reqId);

            sw.Restart();
            phase = "findOne";
            var doc = await pipeline.ExecuteAsync(async t =>
                await input.Find(filter).Project(new BsonDocument { { "_id", 0 }, { "ReqId", 1 }, { "CreatedAt", 1 } }).Limit(1).FirstOrDefaultAsync(t).ConfigureAwait(false), ct).ConfigureAwait(false);
            findMs = sw.Elapsed.TotalMilliseconds;
            if (_opt.LogOperations)
                _log.Event(new ReproEvent { Phase = "task.findOne", Ok = true, DurationMs = findMs, TaskId = taskId, ReqId = reqId, ConnId = ConnOf(clientNo), Extra = new Dictionary<string, object?> { ["found"] = doc is not null } });

            for (var calc = 1; calc <= 2; calc++)
            {
                phase = $"calc{calc}";
                await Task.Delay(_opt.CalcDuration, ct).ConfigureAwait(false);

                phase = $"update{calc}";
                sw.Restart();
                var status = calc == 1 ? "calc1-done" : "done";
                await pipeline.ExecuteAsync(async t =>
                    await output.UpdateOneAsync(filter,
                        new BsonDocument("$set", new BsonDocument { { "Status", status }, { "Result", new string('r', 220) }, { "UpdatedAt", DateTime.UtcNow } }),
                        new UpdateOptions { IsUpsert = true }, t).ConfigureAwait(false), ct).ConfigureAwait(false);
                if (_opt.LogOperations)
                    _log.Event(new ReproEvent { Phase = "task.update", Step = $"calc{calc}", Ok = true, DurationMs = sw.Elapsed.TotalMilliseconds, TaskId = taskId, ReqId = reqId, ConnId = ConnOf(clientNo) });
            }

            phase = "end";
            return new TaskResult(true, null, null, total.Elapsed.TotalMilliseconds, findMs, ConnOf(clientNo));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // Stopped by the run (stop timer / deadline / Ctrl+C): not a failure.
            return new TaskResult(false, "cancelled", ex, total.Elapsed.TotalMilliseconds, findMs, ConnOf(clientNo));
        }
        catch (Exception ex)
        {
            phase = ClassifyPhase(ex, phase, _opt.SharedClusterKey || _clientConn.ContainsKey(clientNo));
            _log.Event(ReproEvent.FromException("task.failed", ex, sw.Elapsed.TotalMilliseconds, step: phase, taskId: taskId, reqId: reqId, connId: ConnOf(clientNo)));
            return new TaskResult(false, phase, ex, total.Elapsed.TotalMilliseconds, findMs, ConnOf(clientNo));
        }
        finally
        {
            if (client is not null && _opt.Dispose) { try { DisposeClient(client); } catch { } }
            _clientConn.TryRemove(clientNo, out _);
        }
    }

    /// <summary>Where a task failed, from the exception: server selection, pool checkout, connection open, or the operation itself.</summary>
    public static string ClassifyPhase(Exception ex, string opPhase, bool connectionKnown)
    {
        var m = ex.Message;
        if (ex is TimeoutException && m.Contains("selecting a server", StringComparison.OrdinalIgnoreCase)) return "serverSelection";
        if (ex is TimeoutException && m.Contains("waiting for a connection", StringComparison.OrdinalIgnoreCase)) return "checkout";
        if (ex is MongoWaitQueueFullException || ex.GetType().Name.Contains("PoolPaused")) return "checkout";
        if (ex is MongoConnectionException && (m.Contains("opening", StringComparison.OrdinalIgnoreCase) || !connectionKnown)) return "connect";
        return opPhase;
    }

    private string? ConnOf(int clientNo) => _clientConn.TryGetValue(clientNo, out var c) ? c : null;

    /// <summary>Classifies an exception as a server "408"-like timeout (DocumentDB request timeout) for T3 counting.</summary>
    public static bool Is408(Exception? ex) =>
        ex is MongoExecutionTimeoutException
        || (ex is MongoCommandException mce && (mce.Code == 50 || mce.ErrorMessage?.Contains("408") == true))
        || ex?.Message.Contains("408", StringComparison.Ordinal) == true;
}
