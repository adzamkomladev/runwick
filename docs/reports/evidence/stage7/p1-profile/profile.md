# Single add profile, PostgreSQL (client and server)

Host: shared 8-core VM, load 1 to 4 (other sessions building), bench-pg through the mapped port 127.0.0.1:55499. NOT the reference host: absolute numbers are about 4x slower than GitHub (7.3 ms per add here against 1.85 ms), so read shares, not microseconds. One caller, 1 KiB payload, 20,000 adds, runs of 5,000 to 20,000. Raw files sit beside this one.

## Where one add goes (this host, mean 7.27 ms)

| Part | Time | Note |
|---|---:|---|
| Client build on the critical path | 0.42 ms | |
| Call batch (set_config, plan guard, dispatch_v4) | 5.39 ms | server CPU about 3.9 ms, the rest transport and wake-ups |
| COMMIT round trip | 1.45 ms | server CPU about 0.25 ms |

Round trips per add: 2 (tcpdump: one 2,614-byte push and one 12-byte COMMIT; BEGIN is not a separate packet). A bare `SELECT 1` through the mapped port costs 0.35 ms here, 0.07 ms on the docker bridge: the port mapping adds about 0.28 ms per round trip.

## Server (PostgreSQL backends)

CPU per add 4.16 ms (cgroup 4.06 to 4.50; two pooled backends alternate, 2.05 each). Per add: 4.67 rows inserted, 0.93 updated, 56 buffer accesses, 10 plpgsql functions. pg_stat_statements is not loaded. Share of backend CPU (perf, 6,482 samples):

| Item | Share | µs per add |
|---|---:|---:|
| CHECK constraints on the inserted tables (46 CHECKs on 5 tables, jobs alone 18) | 15.6% | 650 |
| Executor start of the embedded statements | 14.3% | 590 |
| Plan cache validation and planning | 6.4% (+1.1% parse) | 270 |
| Commit, of which deferred trigger 3.3% | 5.4% | 220 |
| Index inserts | 4.1% | 170 |
| Network read | 3.4% | 140 |
| Heap insert and update | 1.5% | 60 |
| WAL flush CPU | 0.6% | 25 |

Per function self time (track_functions, ms per add): dispatch core 1.48, receipt 0.41, gate 0.25, plan guard 0.24, finalize 0.22, wrapper 0.14, assert_decided 0.13, payload check 0.07.

## Client

Process CPU about 2.6 ms per add, but only about 0.4 ms is on the critical path; the rest is thread pool spinning and GC suspension. 104 KB allocated per add, one gen0 GC per 39 adds, GC pause 36 µs per add, 3.7 thread pool work items per add. Sampled CPU by category, µs per add (sampler plus gc-verbose inflate it, trust the order):

| Category | µs |
|---|---:|
| Thread pool spin and locks | 679 |
| GC suspension | 654 |
| Payload encode, fingerprint, digest | 425 |
| Npgsql read, socket | 378 |
| Runwick pipeline | 193 |
| Connection string rebuild per add (`ListenConnectionString()` is evaluated for the fault session even when no fault planner exists) | 183 |
| Npgsql parameter writing | 132 |
| Capabilities JSON rebuilt per call | 64 |

## Answer

If both sides were cut to the floor (one round trip, no CHECK re-evaluation, fewer embedded statements, cached strings), I expect about 600 to 700 jobs/s here (now 140 to 148) and about 1,600 to 2,000 jobs/s on the GitHub reference (now 540). This is an estimate from shares, not a run.

Largest removable costs, microseconds on this host:
1. COMMIT round trip, by running the batch as one implicit transaction: about 1,100 µs.
2. CHECK constraints re-parsed and evaluated per insert statement: about 650 µs (move to triggers-free design, fewer CHECKs, or validate in the function).
3. Executor start and plan validation of the embedded statements (count not measured), including the 235 µs plan guard: about 850 µs.

Quick client win: connection string and capabilities JSON, about 250 µs.
