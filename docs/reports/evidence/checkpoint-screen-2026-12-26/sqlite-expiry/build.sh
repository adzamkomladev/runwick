set -eu
cd "$(dirname "$0")/snapshot"
proj=tests/Runwick.Sqlite.Tests
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
nice -n 12 dotnet build -m:1 --no-restore -c Release "$proj" > "../$1-build.log" 2>&1 || { tail -12 "../$1-build.log"; exit 1; }
