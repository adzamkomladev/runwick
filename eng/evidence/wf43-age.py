"""Move one completed repair fixture back 30 days; only the worker may expire it."""
import datetime
import json
import sqlite3
import subprocess
import sys
import uuid

store, holder, db, run = sys.argv[1:]
identity = uuid.UUID(run)


def docker(*args):
    return subprocess.check_output(["docker", "exec", holder, *args], text=True).strip()


if store == "sqlite":
    with sqlite3.connect(f"file:{db}?mode=rw", uri=True) as conn:
        changed = conn.execute("""UPDATE runwick_wf_runs
            SET created_at=created_at-2592000000, completed_at=completed_at-2592000000
            WHERE run_id=? AND state='completed'""", (identity.bytes,)).rowcount
elif store == "postgres":
    changed = int(docker("psql", "-XAtq", "-U", "postgres", "-v", "ON_ERROR_STOP=1", "-c",
                         f"""UPDATE runwick.wf_runs SET created_at=created_at-interval '30 days',
                         completed_at=completed_at-interval '30 days'
                         WHERE run_id='{identity}' AND state='completed' RETURNING 1"""))
elif store == "redis":
    prefix = "rw:{636f6e73756d6572}:wf:"
    key = prefix + identity.hex

    def redis(*args):
        return json.loads(docker("redis-cli", "--json", "-e", *args))

    original = redis("HGET", key, "doc")
    doc = json.loads(original)
    if doc["State"] != "completed":
        sys.exit("repair not completed")
    for field in ("CreatedAt", "CompletedAt"):
        stamp = doc[field]
        date = datetime.date.fromisoformat(stamp[:10]) - datetime.timedelta(days=30)
        doc[field] = date.isoformat() + stamp[10:]  # preserve sub-microsecond precision
    # This disposable namespace contains only a handful of runs. Update
    # both creation indexes (inverted ticks) and retention in one script.
    indexes = ["c", "done"] + ["k:" + cell for cell in redis("ZRANGE", prefix + "ix:cells", "0", "-1")]
    moves = []
    for index in indexes:
        name = prefix + "ix:" + index
        for member in redis("ZRANGE", name, "0", "-1"):
            if member.endswith("|" + identity.hex):
                ticks = int(member[:19]) + (-1 if index == "done" else 1) * 25920000000000
                moves.extend([name, member, f"{ticks:019d}{member[19:]}"])
    if len(moves) != 9 or moves[0] != prefix + "ix:c" or moves[3] != prefix + "ix:done":
        sys.exit("unexpected creation or retention indexes")
    changed = redis("EVAL", """
        if redis.call('HGET',KEYS[1],'doc') ~= ARGV[1] then return 0 end
        for i=3,#ARGV,3 do
          if not redis.call('ZSCORE',ARGV[i],ARGV[i+1]) then return 0 end
        end
        redis.call('HSET',KEYS[1],'doc',ARGV[2])
        for i=3,#ARGV,3 do
          redis.call('ZREM',ARGV[i],ARGV[i+1])
          redis.call('ZADD',ARGV[i],0,ARGV[i+2])
        end
        return 1
        """, "1", key, original, json.dumps(doc, separators=(",", ":")), *moves)
else:
    sys.exit("unknown store")
if changed != 1:
    sys.exit("expected one completed repair")
