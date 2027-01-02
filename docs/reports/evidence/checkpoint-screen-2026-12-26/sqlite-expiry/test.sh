set -eu
cd "$(dirname "$0")/snapshot"
proj=tests/Runwick.Sqlite.Tests
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
bash ../build.sh "$1"
nice -n 12 dotnet test "$proj" --no-build -c Release --filter "FullyQualifiedName~SqliteDetailRetentionTests|FullyQualifiedName~QueuedRetentionProbe" --results-directory "$(dirname "$PWD")" --logger "trx;LogFileName=$1.trx" > "../$1-test.log" 2>&1 || { tail -36 "../$1-test.log"; exit 1; }
tail -6 "../$1-test.log"
