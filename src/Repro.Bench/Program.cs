using MongoDB.Driver;
using Repro.Common.Cli;

namespace Repro.Bench;

public static class Program
{
    private const string Usage = """
        Repro.Bench - capability benchmark, Azure DocumentDB vs self-managed MongoDB 8.0 (docs/capability-bench-plan.md)

        Common options (every command):
          --target docdb|mongo  (or REPRO_TARGET)   --tier M50 (label)   [--ha off|on] [--run-no 1] [--deadline-kst 23:30|none]
        Data: seed both systems first with Repro.Aging (REPRO_TARGET=docdb|mongo): setup --variants aged --shard false; seed --variant aged

        H - HPC / batch suite (ramps: --levels --step-sec 120 --settle-sec 15 --warmup-sec 60; stop when gain < 5 %, p99 > 10x, errors > 5 %)
          h1  [--count 200] [--interval-ms 500]                    new-connection phases, serial
          h2  [--rates 100,300,600,1200,2400] [--step-sec 120] [--load-vm-count N]   new connections/s (TOTAL across VMs)
          h3  [--step 2000] [--max 20000] [--hold-sec 60] [--open-rate 200] [--load-vm-count N]   held idle authenticated connections
          h4  [--idle-min 30] [--clients 176]                      burst after idle
          h5  --variant cold|hot [--hot-docs 20000] [--levels 64,...,2048]   indexed FindOne
          h6  --variant update|insert [--levels ...]               update ~300 B / insert 47 KB into bench_scratch (dropped)
          h7  [--levels 176] [--step-sec 180] [--calc-ms 200]      customer task (new client, FindOne, 2 updates)
          h8  [--inflight 256] [--walkers 4] [--step-sec 180]      neighbour p99 with concurrent index walks
          h9  [--levels 1,16,64,256] [--docs 10000] [--step-sec 60]   $inc on one hot document vs spread
        L - long run
          l1  --rate <updates/s> [--duration-min 60]               update churn: storage, p99 over time
          l2  --rate <updates/s> [--duration-min 60] [--hold-cursor-min 30]   same with a held cursor
          l3  [--gb 10] [--keep]                                   compression of realistic JSON-like documents
        Q - query engine (qsetup first)
          qsetup [--count 2000000]                                 bench_q (~1 KB docs, 7 indexes)
          q   [--ids Q1,Q2,Q3,Q4,Q5,Q6,Q7,Q8,Q12,Q13]               explain + timing per check
          q9                                                       T5 shapes on calc_input (client maxTimeMS 150 s)
          q10 [--count 10000000] [--doc-kb 2] [--writers 64]       index build under write load (bench_idx, dropped)
          q11                                                      limits: transaction 35/65 s, idle cursor 11 min, maxTimeMS 200 s
          q14 [--count 2000000] [--wait-min 30] [--keep]           statistics warm-up after a bulk load
          q15                                                      compatibility list
          q16 [--sizes 1000000,5000000,20000000] [--doc-kb 2] [--settle-min 10] [--keep]   growth to timeout
        M - migration
          m2  [--count 200]                                        change stream lag
        S / A - continuity probe during a transition
          probe --transition "S4 M40->M50 HA on" [--duration-min 60] [--retry-writes false] [--clients 4] [--interval-ms 100]
                [--newconn-ms 1000] [--stop-file C:\repro-jobs\probe-stop.flag]
        C - capacity tests (DocumentDB tiers vs MongoDB; synthetic numbers, not customer operations)
          Multi-VM: every VM gets the same --start-utc 2027-01-05T01:00:00Z --run-key <id> --load-vm-count N and its own --vm-index i.
          Use --deadline-kst none for runs that cross 23:30 KST.
          cseed [--mode seed|reset|verify]   20,000 x 48 KiB inputs + 20,000 x 512 B outputs, {ReqId:1} (bench_cap_in / bench_cap_out)
          cgate [--connections 1000] [--tasks 100]   go/no-go: TLS+auth, own connection per task and cleanup, reads, MatchedCount == 1 (exit 1 = stop)
          ca  [--stages 5000,10000,20000,30000,40000,50000] [--max-total 50000 (up to 100000)] [--hold-sec 60] [--open-rate 200] [--sample-rate 20]
              held connections, cumulative stages (rates are TOTAL across VMs); stops at the first invalid stage
          cb  [--mode a|b] [--rates 270,405,540,675] [--p99-limit-ms 1500] [--step-sec 240] [--warmup-sec 60] [--gap-sec 60] [--calc-ms 200] [--pool 256] [--repeat-best true]
              task throughput, open loop. a = own connection per task, b = one pooled client per load VM. Stops at the first invalid stage,
              repeats the last valid one; reports the DB ceiling candidate or "not confirmed" (judgment v2, docs\capbench-design.ko.md section 13)
          cprof [--tasks 300] [--concurrency 8] [--calc-ms 200] [--variants v1-create,...] [--label local] [--out file.json] [--seed true]
              client CPU per task, split by step (create, monitor, TLS+SCRAM, read, updates, calc, pooled); profiling only
        """;

    public static async Task<int> Main(string[] argv)
    {
        Args a;
        try { a = new Args(argv); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine(Usage); return 2; }
        try
        {
            return a.Command switch
            {
                "h1" => await Connections.H1Async(a),
                "h2" => await Connections.H2Async(a),
                "h3" => await Connections.H3Async(a),
                "h4" => await Connections.H4Async(a),
                "h5" => await Workloads.H5Async(a),
                "h6" => await Workloads.H6Async(a),
                "h7" => await Workloads.H7Async(a),
                "h8" => await Workloads.H8Async(a),
                "h9" => await Workloads.H9Async(a),
                "l1" => await LongRun.ChurnAsync(a, "L1"),
                "l2" => await LongRun.ChurnAsync(a, "L2"),
                "l3" => await LongRun.L3Async(a),
                "qsetup" => await Queries.QSetupAsync(a),
                "q" => await Queries.QAsync(a),
                "q9" => await Queries.Q9Async(a),
                "q10" => await Queries.Q10Async(a),
                "q11" => await Queries.Q11Async(a),
                "q14" => await Queries.Q14Async(a),
                "q15" => await Queries.Q15Async(a),
                "q16" => await Queries.Q16Async(a),
                "m2" => await Queries.M2Async(a),
                "probe" => await Continuity.ProbeAsync(a),
                "cseed" => await Capacity.SeedAsync(a),
                "cgate" => await Capacity.GateAsync(a),
                "ca" => await Capacity.AAsync(a),
                "cb" => await Capacity.BAsync(a),
                "cprof" => await CapProfile.RunAsync(a),
                "drop" => await DropAsync(a),
                "colls" => await CollsAsync(a),
                _ => Help(),
            };
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }

    private static int Help() { Console.WriteLine(Usage); return 2; }

    /// <summary>colls: size / storageSize / index size of every collection in the benchmark database (storage checks).</summary>
    private static async Task<int> CollsAsync(Args a)
    {
        await using var b = await Bench.StartAsync("COLLS", a, []);
        using var c = b.Client(2);
        var db = c.GetDatabase(Repro.Common.Data.Names.Database);
        double total = 0;
        foreach (var n in (await (await db.ListCollectionNamesAsync(cancellationToken: b.Ct)).ToListAsync(b.Ct)).OrderBy(x => x))
        {
            var m = await LongRun.StorageAsync(db, n, b.Ct);
            double Gb(string k) { if (m.TryGetValue(k, out var v) && v is double x) return x / 1024 / 1024 / 1024; return 0.0; }
            total += Gb("storageSize") + Gb("totalIndexSize");
            b.Log.Info($"{n}: count {(m.TryGetValue("count", out var cnt) ? cnt : "?")}, size {Gb("size"):0.0} GB, storage {Gb("storageSize"):0.0} GB, indexes {Gb("totalIndexSize"):0.0} GB.");
        }
        b.Log.Result($"Total storage + indexes: {total:0.0} GB.");
        b.Run.Footer(Repro.Common.Logging.Verdict.NotReproduced, $"{total:0.0} GB");
        return 0;
    }

    /// <summary>drop --colls a,b [--target ...]: drops bench scratch collections (only bench_* names).</summary>
    private static async Task<int> DropAsync(Args a)
    {
        var colls = a.List("colls", "");
        if (colls.Length == 0 || colls.Any(c => !c.StartsWith("bench_", StringComparison.Ordinal))) throw new ArgumentException("--colls must list bench_* collections.");
        await using var b = await Bench.StartAsync("DROP", a, [new("colls", string.Join(",", colls))]);
        using var c = b.Client(2);
        foreach (var n in colls) { await c.GetDatabase(Repro.Common.Data.Names.Database).DropCollectionAsync(n, b.Ct); b.Log.Info($"Dropped {n}."); }
        b.Run.Footer(Repro.Common.Logging.Verdict.NotReproduced, "dropped " + string.Join(",", colls));
        return 0;
    }
}
