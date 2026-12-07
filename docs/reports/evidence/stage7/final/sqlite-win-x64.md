# Windows x64 SQLite qualification

The GitHub-hosted Windows Server 2025 job ran `Case=SQL-08` with .NET SDK 10.0.403. The test opens a real SQLite store and checks the loaded engine's version is at least 3.38 with a source ID. It also checks that a simulated 3.37.2 engine is refused.

| Candidate | SQL-08 | Additional Windows checks |
|---|---|---|
| `907ac96f` | 1 passed | CLI publish stopped during a Windows RID-specific locked restore. |
| `248ef494` | 1 passed | Package verification compared Windows paths with Git's forward-slash paths. |
| `803b5ba5` | 1 passed | All 13 packages passed inspection. The installation smoke opened SQLite but failed when it tried to delete the still-open temporary file. |
| `f5ea4eed` | 1 passed | All 13 packages passed inspection. The fresh package install handled five jobs. The 82 MB single-file CLI passed version, help, migrate and doctor. |

[First SQL-08 result](https://github.com/adzamkomladev/runwick/actions/runs/47897353464/artifacts/16095920271) · [Second CI run](https://github.com/adzamkomladev/runwick/actions/runs/47898029496) · [Third CI run](https://github.com/adzamkomladev/runwick/actions/runs/47898716393)

The stage branch fixes the temporary-file cleanup by deleting the scratch directory after the .NET process exits. The passing run used the candidate source before the package version was bumped, so the smoke labels its local packages 0.2.0. [Passing Windows job](https://github.com/adzamkomladev/runwick/actions/runs/47903853490/job/146923427999)
