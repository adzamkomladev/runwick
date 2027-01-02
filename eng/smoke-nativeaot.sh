#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
out=artifacts/nativeaot
dotnet publish samples/Runwick.NativeAot -c Release -r linux-x64 \
  --artifacts-path "$out" -o "$out/app" -p:RunwickNativeSmoke=true -p:RestoreLockedMode=false
bin="$out/app/Runwick.NativeAot"
"$bin"
if [[ -n ${RUNWICK_AOT_POSTGRES:-} ]]; then "$bin" postgres; fi
if [[ -n ${RUNWICK_AOT_REDIS:-} ]]; then "$bin" redis; fi
