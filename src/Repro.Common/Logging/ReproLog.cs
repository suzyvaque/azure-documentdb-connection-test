using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Repro.Common.Logging;

public enum Level { INFO, WARN, FAIL, RESULT }

/// <summary>One machine-log event (one JSONL line). Field names follow README section 7.1.</summary>
public sealed class ReproEvent
{
    public DateTime TsUtc { get; init; } = DateTime.UtcNow;
    public string? Step { get; init; }
    public string? TaskId { get; init; }
    public string? ReqId { get; init; }
    public string? ConnId { get; init; }
    public required string Phase { get; init; }
    public double? DurationMs { get; init; }
    public bool? Ok { get; init; }
    public string? ExType { get; init; }
    public string? InnerExType { get; init; }
    public string? Message { get; init; }
    public IReadOnlyDictionary<string, object?>? Extra { get; init; }

    public static ReproEvent FromException(string phase, Exception ex, double? durationMs = null, string? step = null,
        string? taskId = null, string? reqId = null, string? connId = null) => new()
    {
        Phase = phase,
        Ok = false,
        DurationMs = durationMs,
        Step = step,
        TaskId = taskId,
        ReqId = reqId,
        ConnId = connId,
        ExType = ex.GetType().Name,
        InnerExType = Innermost(ex)?.GetType().Name,
        Message = Scrub.Text(ex.Message),
    };

    public static Exception? Innermost(Exception ex)
    {
        var cur = ex.InnerException;
        if (cur is null) return null;
        while (cur.InnerException is not null) cur = cur.InnerException;
        return cur;
    }
}

/// <summary>
/// Fire-and-forget run logger. The test path only calls TryWrite on a bounded in-memory channel
/// (never blocks, never throws); when full, the item is dropped and counted. One background task
/// writes {test}-{vm}-{yyyyMMdd-HHmm}.jsonl and .log under {LogRoot}\{runId}\. Nothing is sent over
/// the network - Azure Monitor Agent ships the files.
/// </summary>
public sealed class ReproLog : IAsyncDisposable
{
    public const int DefaultCapacity = 100_000;

    private readonly Channel<object> _channel;
    private readonly Task _writer;
    private readonly RunContext _ctx;
    private readonly bool _echo;
    private long _dropped;
    private long _written;

    public RunContext Context => _ctx;
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Written => Interlocked.Read(ref _written);
    public string JsonlPath { get; }
    public string HumanPath { get; }

    public ReproLog(RunContext ctx, int capacity = DefaultCapacity, bool echoHumanToConsole = true)
    {
        _ctx = ctx;
        _echo = echoHumanToConsole;
        Directory.CreateDirectory(ctx.RunDir);
        JsonlPath = Path.Combine(ctx.RunDir, ctx.FileStem + ".jsonl");
        HumanPath = Path.Combine(ctx.RunDir, ctx.FileStem + ".log");
        _channel = Channel.CreateBounded<object>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite returns false when full -> counted drop
            SingleReader = true,
            SingleWriter = false,
        });
        _writer = Task.Factory.StartNew(WriteLoopAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Queue a machine event. Never blocks or throws.</summary>
    public void Event(ReproEvent e)
    {
        try { if (!_channel.Writer.TryWrite(e)) Interlocked.Increment(ref _dropped); }
        catch { Interlocked.Increment(ref _dropped); }
    }

    /// <summary>Queue a human sentence; the prefix "{HH:mm:ss.fff KST} [{test}] [{vm}] [{level}]" is added here.</summary>
    public void Human(Level level, string sentence)
    {
        var line = HumanFormat.Line(DateTime.UtcNow, _ctx.Test, _ctx.Vm, level, sentence);
        try { if (!_channel.Writer.TryWrite(new HumanLine(line))) Interlocked.Increment(ref _dropped); }
        catch { Interlocked.Increment(ref _dropped); }
    }

    public void Info(string s) => Human(Level.INFO, s);
    public void Warn(string s) => Human(Level.WARN, s);
    public void Fail(string s) => Human(Level.FAIL, s);
    public void Result(string s) => Human(Level.RESULT, s);

    private sealed record HumanLine(string Text);

    private async Task WriteLoopAsync()
    {
        var utf8 = new UTF8Encoding(false);
        await using var jsonl = new StreamWriter(new FileStream(JsonlPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1 << 16), utf8);
        await using var human = new StreamWriter(new FileStream(HumanPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1 << 14), utf8);
        var buffer = new ArrayBufferWriter<byte>(4096);
        var reader = _channel.Reader;
        var lastFlush = Environment.TickCount64;

        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var item))
            {
                try
                {
                    if (item is ReproEvent e)
                    {
                        buffer.Clear();
                        WriteJson(buffer, e);
                        jsonl.WriteLine(utf8.GetString(buffer.WrittenSpan));
                    }
                    else if (item is HumanLine h)
                    {
                        human.WriteLine(h.Text);
                        if (_echo) Console.WriteLine(h.Text);
                    }
                    Interlocked.Increment(ref _written);
                }
                catch { Interlocked.Increment(ref _dropped); }

                if (Environment.TickCount64 - lastFlush > 1000) await FlushAsync();
            }
            await FlushAsync();
        }

        async Task FlushAsync()
        {
            try { await jsonl.FlushAsync().ConfigureAwait(false); await human.FlushAsync().ConfigureAwait(false); }
            catch { }
            lastFlush = Environment.TickCount64;
        }
    }

    internal void WriteJson(IBufferWriter<byte> buffer, ReproEvent e)
    {
        using var w = new Utf8JsonWriter(buffer);
        w.WriteStartObject();
        w.WriteString("tsUtc", e.TsUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"));
        w.WriteString("tsKst", Kst.FromUtc(e.TsUtc).ToString("yyyy-MM-dd HH:mm:ss.fff"));
        w.WriteString("runId", _ctx.RunId);
        w.WriteString("test", _ctx.Test);
        WriteOpt(w, "step", e.Step);
        w.WriteString("vm", _ctx.Vm);
        w.WriteString("profile", _ctx.Profile);
        WriteOpt(w, "taskId", e.TaskId);
        WriteOpt(w, "reqId", e.ReqId);
        WriteOpt(w, "connId", e.ConnId);
        w.WriteString("phase", e.Phase);
        if (e.DurationMs is { } d) w.WriteNumber("durationMs", Math.Round(d, 3));
        if (e.Ok is { } ok) w.WriteBoolean("ok", ok);
        WriteOpt(w, "exType", e.ExType);
        WriteOpt(w, "innerExType", e.InnerExType);
        WriteOpt(w, "message", e.Message);
        if (e.Extra is { Count: > 0 })
        {
            w.WritePropertyName("extra");
            JsonSerializer.Serialize(w, e.Extra);
        }
        w.WriteEndObject();
    }

    private static void WriteOpt(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null) w.WriteString(name, value);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        try { await _writer.ConfigureAwait(false); } catch { }
    }
}
