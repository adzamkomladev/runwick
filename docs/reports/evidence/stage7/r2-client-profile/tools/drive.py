#!/usr/bin/env python3
"""drive.py NAME TOOL [--delay S --dur S] -- bench args...   TOOL: plain|counters|perf|trace|wire"""
import os, subprocess, sys, time, signal, re, json
S = os.path.dirname(os.path.abspath(__file__))
W = "/root/work/Spindle/.claude/worktrees/stage7-main-b242e9"
name, tool = sys.argv[1], sys.argv[2]; i = sys.argv.index("--"); opts = sys.argv[3:i]; bargs = sys.argv[i+1:]
delay = float(opts[opts.index("--delay")+1]) if "--delay" in opts else 3
dur = float(opts[opts.index("--dur")+1]) if "--dur" in opts else 8
O = f"{S}/runs/{name}-{tool}"; os.makedirs(O, exist_ok=True)
env = dict(os.environ, DOTNET_ROOT=os.path.expanduser("~/.dotnet"), DOTNET_NOLOGO="1")
env["PATH"] = os.path.expanduser("~/.dotnet") + ":" + os.path.expanduser("~/.dotnet/tools") + ":" + env["PATH"]
if tool == "perf": env.update(DOTNET_PerfMapEnabled="3", DOTNET_ReadyToRun="0", DOTNET_EnableWriteXorExecute="0")
if tool == "trace": env.update(DOTNET_ReadyToRun="0")
def sh(c): return subprocess.run(c, shell=True, capture_output=True, text=True).stdout.strip()
sh("docker exec bench-redis redis-cli FLUSHALL"); db = sh("docker exec bench-redis redis-cli DBSIZE"); open(f"{O}/dbsize.txt","w").write(db+"\n")
assert db.endswith("0") and "(integer) 0" in db or db == "0", db
open(f"{O}/uptime.txt","w").write("before: " + sh("uptime") + "\n")
td = None
if tool == "wire":
    td = subprocess.Popen(["tcpdump","-i","lo","-n","-s","96","-tt","-l","tcp port 56392"], stdout=open(f"{O}/lo.txt","w"), stderr=open(f"{O}/tcpdump.log","w")); time.sleep(1)
log = open(f"{O}/bench.err","w")
b = subprocess.Popen(["dotnet", f"{W}/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll", "bench", "--store", "redis", "--redis", "127.0.0.1:56392", "--redis-reuse", "--out", f"{O}/result.json", "--payload", "1024", *bargs], env=env, stdout=open(f"{O}/bench.out","w"), stderr=log)
pid = b.pid; stat = open(f"{O}/cpu.csv","w"); stat.write("t,utime,stime,rss_kb\n")
def phases():
    return {m.group(1): int(m.group(2)) for m in re.finditer(r"@@PHASE (\S+) (\d+)", open(f"{O}/bench.err").read())}
tool_p = None; started = False; t0 = None
while b.poll() is None:
    time.sleep(0.25)
    try:
        f = open(f"/proc/{pid}/stat").read().rsplit(")",1)[1].split(); stat.write(f"{time.time():.3f},{f[11]},{f[12]},{int(f[21])*4}\n")
    except OSError: pass
    ph = phases()
    if not started and "timed-start" in ph:
        started = True; t0 = time.time()
        if tool == "counters":
            tool_p = subprocess.Popen(["dotnet-counters","collect","-p",str(pid),"--refresh-interval","1","--counters","System.Runtime","--format","csv","-o",f"{O}/counters.csv"], env=env, stdout=open(f"{O}/counters.log","w"), stderr=subprocess.STDOUT)
        elif tool == "trace":
            tool_p = subprocess.Popen(["dotnet-trace","collect","-p",str(pid),"--providers","Microsoft-Windows-DotNETRuntime:0x1:5","--duration",f"00:00:{int(dur):02d}","-o",f"{O}/trace.nettrace"], env=env, stdout=open(f"{O}/trace.log","w"), stderr=subprocess.STDOUT)
        elif tool == "perf":
            time.sleep(delay)
            tool_p = subprocess.Popen(["perf","record","-F","999","-g","-p",str(pid),"-o",f"{O}/perf.data","--","sleep",str(int(dur))], env=env, stdout=open(f"{O}/perf.log","w"), stderr=subprocess.STDOUT)
            open(f"{O}/perf-window.txt","w").write(f"{time.time()-dur:.3f} start-ish\n")
b.wait()
if tool_p:
    try: tool_p.wait(timeout=30)
    except subprocess.TimeoutExpired: tool_p.send_signal(signal.SIGINT); tool_p.wait(timeout=30)
if td: time.sleep(0.5); td.send_signal(signal.SIGINT); td.wait()
open(f"{O}/uptime.txt","a").write("after: " + sh("uptime") + "\n")
json.dump({"pid": pid, "phases": phases(), "rc": b.returncode, "t0": t0}, open(f"{O}/meta.json","w"))
print(name, tool, "rc", b.returncode, phases())
