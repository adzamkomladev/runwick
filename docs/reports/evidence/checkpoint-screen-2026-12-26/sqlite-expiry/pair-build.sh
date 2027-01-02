set -eu
s=$(cd "$(dirname "$0")" && pwd)
cd "$s/snapshot"
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
proj=tests/Runwick.Sqlite.Tests
src=src/Runwick.Sqlite
bash "$s/build.sh" probe
dir="$s/arms"
mkdir "$dir"
cp -a "$proj/bin/Release/net10.0" "$dir/after"
cp -a "$dir/after" "$dir/before"
git apply -R --check "$s/sqlite-expiry-driver.patch"
git apply -R "$s/sqlite-expiry-driver.patch"
trap 'cd "$s/snapshot";git apply "$s/sqlite-expiry-driver.patch"' EXIT
nice -n 12 dotnet build -m:1 --no-restore -c Release "$src" > "$s/probe-before.log" 2>&1 || { tail "$s/probe-before.log"; exit 1; }
cp "$src/bin/Release/net10.0"/Runwick.Sqlite.{dll,pdb,xml} "$dir/before/"
cd "$dir";python3 -B - <<'PY'
from pathlib import Path
import hashlib
def hashes(path):
 return {str(p.relative_to(path)):hashlib.sha256(p.read_bytes()).hexdigest() for p in Path(path).rglob('*') if p.is_file()}
a,b=hashes("before"),hashes("after")
assert a.keys()==b.keys()
changed=sorted(k for k in a if b[k]!=a[k])
print(len(a),"files per arm, differing:",changed)
assert changed==['Runwick.Sqlite.dll','Runwick.Sqlite.pdb']
PY
(cd "$dir" && find after before -type f -print0 | sort -z | xargs -0 sha256sum > "$s/arms.sha256")
cd "$s/snapshot"
