"""Static plan probe. The managed tests independently capture the actual writer SQL."""
import ctypes as C
import json
from pathlib import Path
import sys

project=Path("src/Runwick.Sqlite")
def explain(lib):
    db=C.c_void_p()
    assert lib.sqlite3_open(b":memory:",C.byref(db)) == 0
    def run(sql):
        rows=[]
        @C.CFUNCTYPE(C.c_int,C.c_void_p,C.c_int,C.POINTER(C.c_char_p),C.POINTER(C.c_char_p))
        def capture(_,n,v,c):
            rows.append(v[n-1].decode())
            return 0
        err=C.c_char_p()
        rc=lib.sqlite3_exec(db,sql.encode(),capture,None,C.byref(err))
        if rc:raise ValueError(err.value)
        return rows
    version=run("select sqlite_version()")[0]
    for path in sorted((project/"Sql").glob("*.sql")):
        run(path.read_text())
    run("PRAGMA trusted_schema=OFF")
    source=(project/"Store/SqliteStore.Retention.cs").read_text().split("static Swept ExpireDetail")[1]
    sub=source.split('ranges[i] = $"""')[1].split('"""')[0]
    statement='EXPLAIN QUERY PLAN '+source.split('c.CommandText = $"""')[1].split('"""')[0]
    cursor='{(cursor is null ? "" : "AND (j.terminal_at, j.job_id) > (@cursor_at, @cursor_id)")}'
    assert cursor in sub
    out={}
    for branches in (1,2):
        for continuation in (False,True):
            leg=sub.replace(cursor, 'AND (j.terminal_at, j.job_id) > (@cursor_at, @cursor_id)' if continuation else '')
            legs=' UNION ALL '.join(leg.replace('{parameter}',f's{i}') for i in range(branches))
            sql=statement.replace('{string.Join(" UNION ALL ", ranges)}',legs)
            lines=run(sql)
            match=[k for k in lines if "runwick_jobs_detail_retention" in k]
            assert len(match)==branches, (version,lines)
            out[f"{branches}-{continuation}"]=match
    lib.sqlite3_close(db)
    return dict(sqlite=version,plans=out)

records=[explain(C.CDLL(lib)) for lib in sys.argv[1:]]
print(json.dumps(records,indent=2))
