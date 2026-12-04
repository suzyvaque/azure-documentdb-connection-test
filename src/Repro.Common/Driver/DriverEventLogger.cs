using System.Collections.Concurrent;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Events;
using Repro.Common.Logging;

namespace Repro.Common.Driver;

/// <summary>
/// Subscribes to driver events and turns connection lifecycle + failures into JSONL events
/// (phase drv.*). The callbacks only queue to ReproLog (non-blocking).
/// connId = "{clientNo}:{localConnectionId}" so connections of different MongoClients don't collide.
/// </summary>
public sealed class DriverEventLogger
{
    private readonly ReproLog _log;
    private readonly bool _logCommands;
    private long _opened;
    private long _openFailed;

    public long Opened => Interlocked.Read(ref _opened);
    public long OpenFailed => Interlocked.Read(ref _openFailed);
    public ConcurrentBag<double> OpenDurationsMs { get; } = [];

    /// <summary>Raised for every successful connection open (local connection id, duration ms).</summary>
    public event Action<int, string, double>? ConnectionOpened;
    /// <summary>Raised for every successful command (client no, connId, command, duration ms).</summary>
    public event Action<int, string, string, double>? CommandSucceeded;

    public DriverEventLogger(ReproLog log, bool logCommands = false)
    {
        _log = log;
        _logCommands = logCommands;
    }

    public static string ConnLabel(int clientNo, ConnectionId? id) =>
        id is null ? $"{clientNo}:-" : $"{clientNo}:{id.LongLocalValue}";

    public Action<ClusterBuilder> Configure(int clientNo, string? taskId = null) => cb =>
    {
        cb.Subscribe<ConnectionOpenedEvent>(e =>
        {
            Interlocked.Increment(ref _opened);
            var ms = e.Duration.TotalMilliseconds;
            OpenDurationsMs.Add(ms);
            var label = ConnLabel(clientNo, e.ConnectionId);
            _log.Event(new ReproEvent { Phase = "drv.conn.opened", Ok = true, DurationMs = ms, ConnId = label, TaskId = taskId, Extra = Srv(e.ConnectionId) });
            ConnectionOpened?.Invoke(clientNo, label, ms);
        });
        cb.Subscribe<ConnectionOpeningFailedEvent>(e =>
        {
            Interlocked.Increment(ref _openFailed);
            _log.Event(ReproEvent.FromException("drv.conn.openFailed", e.Exception, connId: ConnLabel(clientNo, e.ConnectionId), taskId: taskId));
        });
        cb.Subscribe<ConnectionFailedEvent>(e =>
            _log.Event(ReproEvent.FromException("drv.conn.failed", e.Exception, connId: ConnLabel(clientNo, e.ConnectionId), taskId: taskId)));
        cb.Subscribe<ConnectionClosedEvent>(e =>
            _log.Event(new ReproEvent { Phase = "drv.conn.closed", Ok = true, DurationMs = e.Duration.TotalMilliseconds, ConnId = ConnLabel(clientNo, e.ConnectionId), TaskId = taskId }));
        cb.Subscribe<ConnectionPoolCheckingOutConnectionFailedEvent>(e =>
            _log.Event(ReproEvent.FromException("drv.checkout.failed", e.Exception, taskId: taskId)));
        cb.Subscribe<ServerHeartbeatFailedEvent>(e =>
            _log.Event(ReproEvent.FromException("drv.heartbeat.failed", e.Exception, connId: ConnLabel(clientNo, e.ConnectionId), taskId: taskId)));
        cb.Subscribe<CommandFailedEvent>(e =>
            _log.Event(ReproEvent.FromException($"drv.cmd.{e.CommandName}", e.Failure, e.Duration.TotalMilliseconds, connId: ConnLabel(clientNo, e.ConnectionId), taskId: taskId)));
        cb.Subscribe<CommandSucceededEvent>(e =>
        {
            var label = ConnLabel(clientNo, e.ConnectionId);
            if (_logCommands && e.CommandName is not ("hello" or "isMaster" or "saslStart" or "saslContinue"))
                _log.Event(new ReproEvent { Phase = $"drv.cmd.{e.CommandName}", Ok = true, DurationMs = e.Duration.TotalMilliseconds, ConnId = label, TaskId = taskId });
            CommandSucceeded?.Invoke(clientNo, label, e.CommandName, e.Duration.TotalMilliseconds);
        });
    };

    private static Dictionary<string, object?>? Srv(ConnectionId id) =>
        id.LongServerValue is { } s ? new Dictionary<string, object?> { ["serverConnId"] = s } : null;

    /// <summary>
    /// Topology-only subscription for high-rate benchmark clients (no per-connection events): server state / type
    /// changes (with the heartbeat exception that caused them), connection-pool clears and heartbeat failures, so a
    /// run shows why the driver marked the server unavailable. Also sets the server-selection wait queue size
    /// (driver default 500 -> MongoWaitQueueFullException when more operations wait for server selection).
    /// </summary>
    public Action<ClusterBuilder> ConfigureTopology(string label, int maxServerSelectionWaitQueueSize) => cb =>
    {
        cb.ConfigureCluster(s => s.With(maxServerSelectionWaitQueueSize: maxServerSelectionWaitQueueSize));
        cb.Subscribe<ServerDescriptionChangedEvent>(e =>
        {
            var o = e.OldDescription;
            var n = e.NewDescription;
            if (o.State == n.State && o.Type == n.Type) return;
            var ev = n.HeartbeatException is { } hx
                ? ReproEvent.FromException("drv.server.changed", hx, connId: label)
                : new ReproEvent { Phase = "drv.server.changed", Ok = n.State == MongoDB.Driver.Core.Servers.ServerState.Connected, ConnId = label };
            _log.Event(new ReproEvent
            {
                Phase = ev.Phase, Ok = ev.Ok, ConnId = label, ExType = ev.ExType, InnerExType = ev.InnerExType, Message = ev.Message,
                Extra = new Dictionary<string, object?> { ["from"] = $"{o.State}/{o.Type}", ["to"] = $"{n.State}/{n.Type}" },
            });
            _log.Human(n.State == MongoDB.Driver.Core.Servers.ServerState.Connected ? Level.INFO : Level.WARN,
                $"Driver ({label}): server {o.State}/{o.Type} -> {n.State}/{n.Type}{(n.HeartbeatException is { } x ? $" after {x.GetType().Name}: {Scrub.Text(x.Message)}" : "")}.");
        });
        cb.Subscribe<ConnectionPoolClearedEvent>(e =>
        {
            _log.Event(new ReproEvent { Phase = "drv.pool.cleared", Ok = false, ConnId = label });
            _log.Human(Level.WARN, $"Driver ({label}): connection pool cleared.");
        });
        cb.Subscribe<ServerHeartbeatFailedEvent>(e =>
            _log.Event(ReproEvent.FromException("drv.heartbeat.failed", e.Exception, connId: label)));
    };
}
