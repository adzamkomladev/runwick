set -eu
cd "$(dirname "$0")/snapshot"
proj=tests/Runwick.Contract.Tests
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1 RUNWICK_TEST_STORES=Sqlite
nice -n 12 dotnet restore --locked-mode "$proj" > "../contracts-restore.log" 2>&1 || { tail ../contracts-restore.log; exit 1; }
nice -n 12 dotnet build -m:1 --no-restore -c Release "$proj" > "../contracts-build.log" 2>&1 || { tail -12 "../contracts-build.log"; exit 1; }
nice -n 12 dotnet test "$proj" --no-build -c Release --filter "FullyQualifiedName~Retention" --results-directory "$(dirname "$PWD")" --logger 'trx;LogFileName=contracts.trx' > "../contracts-test.log" 2>&1 || { tail -20 "../contracts-test.log"; exit 1; }
tail -5 ../contracts-test.log
