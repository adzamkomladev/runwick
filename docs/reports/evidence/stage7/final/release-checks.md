# v0.3.0 local release checks (HEAD 1ecafdf3)

All six steps passed on the first run (exit code 0). No retries were needed. 0 warnings in every log.

1. eng/check-package-graph.sh: exit 0. "package graph OK (13 packages built, 0 reserved)".
2. eng/check-release.sh: exit 0. "release check passed"; all packages packed, 0 warnings.
3. eng/check-licenses.sh: exit 0. "licence check passed"; 89 npm production packages, all MIT or Apache-2.0.
4. dotnet test Runwick.Core.Tests --filter Item=SP-030: exit 0. Passed 3, Failed 0, Skipped 0.
5. eng/smoke-package-install.sh linux-x64: exit 0. "package install smoke OK (Runwick 0.3.0)".
6. eng/smoke-cli-publish.sh linux-x64: exit 0. "single-file publish smoke OK (81M)".

Packed version: Runwick.0.3.0.nupkg (all files are 0.3.0).
Package count: 13 .nupkg files in artifacts/packages (each with a matching .snupkg).
Build server shut down at the end.
