using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Logging;
using Repro.Common.Probe;
using Xunit;

namespace Repro.Tests;

public class ScramTests
{
    [Fact]
    public void ClientFinal_matches_RFC7677_vector()
    {
        const string nonce = "rOprNGfwEbeRWgbNEkqO";
        var bare = Scram.ClientFirstBare("user", nonce);
        const string serverFirst = "r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096";

        var (final, serverSig) = Scram.ClientFinal(bare, serverFirst, "pencil", nonce);

        Assert.Equal("c=biws,r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,p=dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ=", final);
        Assert.Equal("6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=", serverSig);
    }

    [Fact]
    public void ClientFinal_rejects_server_nonce_that_does_not_extend_client_nonce() =>
        Assert.Throws<InvalidOperationException>(() => Scram.ClientFinal("n=u,r=abc", "r=xyz123,s=AAAA,i=4096", "p", "abc"));

    [Fact]
    public void EscapeUser_escapes_equals_and_comma() => Assert.Equal("a=3Db=2Cc", Scram.EscapeUser("a=b,c"));
}

public class OpMsgTests
{
    [Fact]
    public async Task Encode_then_decode_round_trips_the_command()
    {
        var cmd = new BsonDocument { { "find", "calc_input_fresh" }, { "filter", new BsonDocument("ReqId", "x") }, { "$db", "octagon_test" } };
        var bytes = OpMsg.Encode(cmd, requestId: 7);

        Assert.Equal(bytes.Length, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(OpMsg.OpCode, BitConverter.ToInt32(bytes, 12));
        Assert.Equal(cmd, OpMsg.Decode(bytes));

        // A stream that closes mid-message surfaces as EndOfStreamException (the production symptom).
        var truncated = new MemoryStream(bytes[..10]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => OpMsg.RoundTripAsync(new DuplexStub(truncated), cmd, CancellationToken.None));
    }

    private sealed class DuplexStub(Stream read) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}

public class ReproLogTests
{
    private static RunContext Ctx(string dir) => new()
    {
        RunId = "T0-20260101-0900-abcdef12", Test = "T0", Vm = "vm-test", Profile = "bp", LogRoot = dir, StartUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public async Task Full_channel_drops_and_counts_without_blocking()
    {
        var dir = Directory.CreateTempSubdirectory("repro-log-").FullName;
        var log = new ReproLog(Ctx(dir), capacity: 16, echoHumanToConsole: false);
        const int total = 200_000;

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < total; i++) log.Event(new ReproEvent { Phase = "x", DurationMs = i });
        sw.Stop();
        await log.DisposeAsync();

        Assert.True(log.Dropped > 0, "expected drops with a tiny channel");
        Assert.Equal(total, log.Dropped + log.Written);
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"Event() must not block ({sw.ElapsedMilliseconds} ms for {total})");
    }

    [Fact]
    public async Task Writes_jsonl_with_section_7_1_fields_and_human_prefix()
    {
        var dir = Directory.CreateTempSubdirectory("repro-log-").FullName;
        var log = new ReproLog(Ctx(dir), echoHumanToConsole: false);
        log.Event(new ReproEvent { Phase = "t0.tls", DurationMs = 12.3456, Ok = true, ConnId = "raw:50000", Extra = new Dictionary<string, object?> { ["k"] = 1 } });
        log.Event(ReproEvent.FromException("t0.probe", new IOException("outer", new EndOfStreamException("eos"))));
        log.Info("hello");
        await log.DisposeAsync();

        Assert.Equal(Path.Combine(dir, "T0-20260101-0900-abcdef12", "T0-vm-test-20260101-0900.jsonl"), log.JsonlPath);
        var lines = File.ReadAllLines(log.JsonlPath);
        Assert.Equal(2, lines.Length);
        using var j = JsonDocument.Parse(lines[0]);
        foreach (var f in new[] { "tsUtc", "tsKst", "runId", "test", "vm", "profile", "connId", "phase", "durationMs", "ok", "extra" })
            Assert.True(j.RootElement.TryGetProperty(f, out _), $"missing {f}");
        Assert.Equal(12.346, j.RootElement.GetProperty("durationMs").GetDouble());
        using var e = JsonDocument.Parse(lines[1]);
        Assert.Equal("IOException", e.RootElement.GetProperty("exType").GetString());
        Assert.Equal("EndOfStreamException", e.RootElement.GetProperty("innerExType").GetString());

        Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3} KST \[T0\] \[vm-test\] \[INFO\] hello$", File.ReadAllLines(log.HumanPath).Single());
    }
}

public class HumanFormatTests
{
    [Fact]
    public void Header_and_footer_follow_templates()
    {
        Assert.Equal("=== T2 START runId=r1 profile=customer driver=3.11.1 target=db.c params=dispose=false,slots=176 ===",
            HumanFormat.Header("T2", "r1", "customer", "db.c", [new("dispose", "false"), new("slots", "176")]));
        Assert.Equal("=== T2 END duration=26:03:04 attempts=10 ok=8 fail=2 droppedLogs=0 VERDICT=NOT REPRODUCED (why) ===",
            HumanFormat.Footer("T2", new TimeSpan(1, 2, 3, 4), 10, 8, 2, 0, Verdict.NotReproduced, "why"));
    }

    [Fact]
    public void T0_probe_line_marks_unreached_phases()
    {
        var t = new PhaseTimings(1.2, 0.8, 30000, null, null, null, 30002);
        Assert.Equal("Probe #3: DNS 1.2 ms, TCP 0.8 ms, TLS 30000.0 ms, hello - ms, SASL - ms, first query - ms, total 30002.0 ms - FAILED at TLS: TimeoutException",
            HumanFormat.T0Probe(3, t, HumanFormat.T0OutcomeFailed("TLS", "TimeoutException")));
    }

    [Fact]
    public void T2_minute_and_T4_result_lines()
    {
        Assert.Equal("Tasks done 100 (+20/min), live MongoClients 5, ESTABLISHED 10, TIME_WAIT 3, CLOSE_WAIT 1, ephemeral ports 1500/2000 (75%), handles 900, threads 50, errors last min 0",
            HumanFormat.T2Minute(100, 20, 5, 10, 3, 1, 1500, 2000, 900, 50, 0));
        Assert.Equal("Burst result: achieved 48.5 conn/s (target 50), connect p50 10.0 ms p99 20.0 ms max 30.0 ms, slowest phase TLS, failures 0 (none), probe during burst p99 40.0 ms vs baseline 35.0 ms.",
            HumanFormat.T4Result(48.5, 50, 10, 20, 30, "TLS", 0, "", 40, 35));
    }
}

public class ScrubTests
{
    [Theory]
    [InlineData("mongodb+srv://<user>:<password>@x/", "mongodb://<redacted>@x/")]
    [InlineData("<cluster>.global.mongocluster.cosmos.azure.com:10260", "<cluster>.<lab-cluster-host>:10260")]
    [InlineData("zone privatelink.mongocluster.cosmos.azure.com", "zone privatelink.mongocluster.cosmos.azure.com")]
    [InlineData("to 10.50.1.4:10260 and 172.16.0.9", "to <lab-ip>:10260 and <lab-ip>")]
    [InlineData("public 20.1.2.3 stays", "public 20.1.2.3 stays")]
    public void Removes_secrets_hosts_and_private_ips(string input, string expected) => Assert.Equal(expected, Scrub.Text(input));
}

public class DataTests
{
    [Fact]
    public void ReqIds_are_deterministic_guids()
    {
        Assert.Equal(ReqIds.For(42), ReqIds.For(42));
        Assert.NotEqual(ReqIds.For(42), ReqIds.For(43));
        Assert.True(Guid.TryParse(ReqIds.For(7), out _));
    }

    [Fact]
    public void Payload_sizes_stay_in_bounds()
    {
        var fixedGen = new PayloadGenerator(PayloadGenerator.Mode.Fixed);
        var dist = new PayloadGenerator(PayloadGenerator.Mode.Distribution);
        for (var i = 0; i < 2000; i++)
        {
            Assert.InRange(fixedGen.NextPayload().Length, 44 * 1024, 50 * 1024);
            Assert.InRange(dist.NextPayload().Length, 5_900, 58 * 1024);
        }
    }

    [Fact]
    public void RunId_has_test_kst_time_and_short_guid()
    {
        var id = RunContext.NewRunId("T2", new DateTime(2026, 1, 1, 15, 30, 0, DateTimeKind.Utc), Guid.Parse("0123456789abcdef0123456789abcdef"));
        Assert.Equal("T2-20260102-0030-01234567", id);
    }
}

public class ProfileTests
{
    private const string Cs = "mongodb://<user>:<password>@localhost:10260/?tls=true&authMechanism=SCRAM-SHA-256&retrywrites=false&maxIdleTimeMS=120000";

    [Fact]
    public void Bp_profile_applies_recommended_settings()
    {
        var s = ClientProfile.Parse("bp").BuildSettings(Cs);
        Assert.Equal(TimeSpan.FromSeconds(30), s.ServerSelectionTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), s.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), s.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), s.SocketTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), s.MaxConnectionIdleTime);
        Assert.True(s.RetryReads);
        Assert.Equal(1, s.MaxConnectionPoolSize);
        Assert.Equal(0, s.MinConnectionPoolSize);
    }

    [Fact]
    public void Customer_profile_keeps_connection_string_idle_time_unless_overridden()
    {
        var keep = ClientProfile.Parse("customer").BuildSettings(Cs);
        Assert.Equal(TimeSpan.FromSeconds(30), keep.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(120000), keep.MaxConnectionIdleTime);
        Assert.False(keep.RetryWrites);

        var overridden = ClientProfile.Parse("customer", TimeSpan.FromMinutes(10)).BuildSettings(Cs);
        Assert.Equal(TimeSpan.FromMinutes(10), overridden.MaxConnectionIdleTime);
    }
}

public class FailureKindTests
{
    [Fact]
    public void Only_connection_symptoms_count_as_target()
    {
        Assert.True(FailureKinds.IsTarget(new IOException("x", new EndOfStreamException())));
        Assert.True(FailureKinds.IsTarget(new TimeoutException("TLS timed out")));
        Assert.True(FailureKinds.IsTarget(new System.Net.Sockets.SocketException(10054)));
        Assert.False(FailureKinds.IsTarget(new InvalidOperationException("No SRV record.")));
        Assert.False(FailureKinds.IsTarget(new MongoProbeCommandException("saslContinue", 18, "Authentication failed")));
    }
}

public class DeadlineTests
{
    [Fact]
    public async Task ApplyDeadline_targets_next_kst_occurrence_and_none_disables()
    {
        var root = Directory.CreateTempSubdirectory("repro-dl-").FullName;
        await using (var run = new ReproRun("T0", "bp", root))
        {
            run.ApplyDeadline("none");
            Assert.Null(run.DeadlineUtc);
            Assert.False(run.Ct.IsCancellationRequested);
        }

        await using (var run = new ReproRun("T0", "bp", root))
        {
            var inTwoMin = Kst.Now.AddMinutes(2);
            run.ApplyDeadline(inTwoMin.ToString("HH:mm"));
            Assert.NotNull(run.DeadlineUtc);
            var delta = run.DeadlineUtc!.Value - DateTime.UtcNow;
            Assert.InRange(delta.TotalMinutes, 0.5, 2.1);
        }

        await using (var run = new ReproRun("T0", "bp", root))
        {
            // A time that already passed today means tomorrow.
            run.ApplyDeadline(Kst.Now.AddMinutes(-5).ToString("HH:mm"));
            Assert.InRange((run.DeadlineUtc!.Value - DateTime.UtcNow).TotalHours, 23.5, 24.1);
        }
    }
}

public class ClusterSharingTests
{
    private const string Cs = "mongodb://<user>:<password>@localhost:10260/?tls=true&authMechanism=SCRAM-SHA-256&serverSelectionTimeoutMS=500";

    [Fact]
    public void Identical_settings_share_one_registry_cluster_distinct_configurators_do_not()
    {
        var profile = ClientProfile.Parse("customer");
        Action<MongoDB.Driver.Core.Configuration.ClusterBuilder> shared = _ => { };

        using var a = new MongoDB.Driver.MongoClient(profile.BuildSettings(Cs, shared));
        using var b = new MongoDB.Driver.MongoClient(profile.BuildSettings(Cs, shared));
        Assert.Equal(a.Cluster.ClusterId, b.Cluster.ClusterId);

        using var c = new MongoDB.Driver.MongoClient(profile.BuildSettings(Cs, _ => { }));
        using var d = new MongoDB.Driver.MongoClient(profile.BuildSettings(Cs, _ => { }));
        Assert.NotEqual(c.Cluster.ClusterId, d.Cluster.ClusterId);
    }

    [Theory]
    [InlineData("A timeout occurred after 30000ms selecting a server using CompositeServerSelector", "serverSelection")]
    [InlineData("Timed out after 30000ms waiting for a connection from the connection pool.", "checkout")]
    public void ClassifyPhase_uses_the_exception(string message, string expected) =>
        Assert.Equal(expected, Repro.Common.Tasks.TaskRunner.ClassifyPhase(new TimeoutException(message), "findOne", true));
}

public class ArgsTests
{
    [Fact]
    public void Parses_command_options_and_flags_and_rejects_unknown()
    {
        var a = new Args(["t2", "--slots", "176", "--dispose=false", "--once"]);
        Assert.Equal("t2", a.Command);
        Assert.Equal(176, a.Int("slots", 1));
        Assert.False(a.Bool("dispose", true));
        Assert.True(a.Bool("once", false));
        a.EnsureAllUsed();

        var b = new Args(["t0", "--slotz", "1"]);
        Assert.Throws<ArgumentException>(() => b.EnsureAllUsed());
    }
}
