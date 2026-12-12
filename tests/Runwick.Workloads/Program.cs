using Runwick.Workloads;

// Workload runner (07 §14, 15 §11). Modes:
//   run <workload> [--out dir] [--reps n] [--warmup-min m] [--measure-min m] ...   orchestrates one workload
//   worker --conn cs --app a --concurrency n --handler-ms ms --out prefix [--type-ceiling c] [--divisor d]
//          (G-2: --g2 [--queues q:w,..] [--lane-mode m] [--handlers h,..] [--spin] and the policy arguments)
//   produce --conn cs --app a --rate r --out prefix [--payload bytes] [--seed s] [--producer-calls n]
//   produce2 --conn cs --app a --g2 --mode poisson|topup --job kind ...             G-2 producer / lane feeder
//   scheduler | relay | stage --conn cs --app a --g2 ...                           G-2 role processes
//   report --results dir --workloads dir --out file [--gate g2]                      G-1 (or G-2) report case table
//   floor --conn cs [--db rw_perffloor] [--n 200] [--warmup 20] [--out file] [--json file] [--cost-jobs n] [--alloc-profile]
//   bench --mode drain|steady [--n 20000] [--rate 100] [--seconds 120] [--workers 16] [--conn admin-cs] [--out file.json]
//         comparison-benchmark row next to River and pg-boss (eng/bench-compare/run.sh)
//         G5 leases: --fewer-lease-renewals | --lease-seconds n --renew-seconds m, --outage-container c, --lease-crash
//   writefloor --store postgres|redis|sqlite [--callers 1] [--n 2000] [--out file]   cheapest durable 1 KiB write, no Runwick code (Stage 1 cost budgets)
//   perf [--out dir] [--n 100] [--cost-jobs 300] [--idle-s 60] [--p01-measure-min 3] [--skip-p01]   PF-01 run (eng/run-perf.sh)
//   wf --scenario b|c|d|e|f|g|worker --store s ...                                 WF22 workflow benchmarks (WorkflowBench.cs, eng/bench-compare/wf22.sh)
// SP-029: P-03 (payload pressure), P-07 (management under load), P-10 (soak); Sp029Workloads.cs, eng/run-sp029.sh.
// Workloads: G-1 P-01, P-02, P-08a, P-08b, P-08c, G1-M1, G1-M2, G1-M3; G-2 P-04, P-05, P-06r, P-06s, P-09
// (parameters: docs/reports/g2-workloads-design.md).
if (args.Length == 0)
{
    Console.Error.WriteLine("usage: Runwick.Workloads run|worker|produce|produce2|scheduler|relay|stage|report|floor|perf|bench ...");
    return 2;
}

var a = new Args(args[1..]);
return args[0] switch
{
    "worker" => await WorkerMode.RunAsync(a),
    "produce" => await ProducerMode.RunAsync(a),
    "produce2" => await G2ProducerMode.RunAsync(a),
    "scheduler" => await G2Roles.SchedulerAsync(a),
    "relay" => await G2Roles.RelayAsync(a),
    "stage" => await G2Roles.StageAsync(a),
    "run" when a.Positional.Count > 0 && G2Orchestrator.Names.Contains(a.Positional[0]) => await G2Orchestrator.RunAsync(a),
    "run" when a.Positional.Count > 0 && Sp029Workloads.Names.Contains(a.Positional[0]) => await Sp029Workloads.RunAsync(a),
    "run" => await Orchestrator.RunAsync(a),
    "report" => await ReportMode.RunAsync(a),
    "floor" => await FloorMode.RunAsync(a),
    "perf" => await PerfMode.RunAsync(a),
    "bench" => await BenchMode.RunAsync(a),
    "writefloor" => await WriteFloorMode.RunAsync(a),
    "stage2" => await Stage2Mode.RunAsync(a),
    "wf" => await WorkflowBench.RunAsync(a),
    _ => 2,
};
