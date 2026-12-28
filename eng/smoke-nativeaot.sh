#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
out=artifacts/nativeaot
dotnet publish samples/Runwick.NativeAot -c Release -r linux-x64 \
  --artifacts-path "$out" -o "$out/app" -p:RunwickNativeSmoke=true -p:RestoreLockedMode=false
bin="$out/app/Runwick.NativeAot"
destinations=(sqlite)
if [[ -n ${RUNWICK_AOT_POSTGRES:-} ]]; then destinations+=(postgres); fi
if [[ -n ${RUNWICK_AOT_REDIS:-} ]]; then destinations+=(redis); fi
for dest in "${destinations[@]}"; do
  echo "SQLite outbox to $dest"
  "$bin" "$dest"
  if [[ -n ${RUNWICK_AOT_POSTGRES:-} ]]; then
    echo "PostgreSQL outbox to $dest"
    "$bin" "$dest" postgres
  fi
done
