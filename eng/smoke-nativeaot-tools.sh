#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

publish() {
  local project=$1 out=$2
  dotnet publish "$project" -c Release -r linux-x64 --artifacts-path "$out" -o "$out/app" \
    -p:PublishAot=true -p:RunwickNativeSmoke=true -p:RestoreLockedMode=false -p:TrimmerSingleWarn=false
}

publish tests/Runwick.NativeAot.Web artifacts/native-web
artifacts/native-web/app/Runwick.NativeAot.Web

publish src/Runwick.Cli artifacts/native-cli
cli=artifacts/native-cli/app/Runwick.Cli
"$cli" version
"$cli" --agent describe | jq -e '.ok and (.result.commands | length > 0)'
