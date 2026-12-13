You are reviewing one commit in the Runwick repository (a .NET durable job library), checked out in the current directory on branch worktree-agent-a1408f9b8dfcac702.

Commit under review: 4568c089 (parent 5e200975). See it with `git show 4568c089`.

What it does: on the SQLite store, workflow writes (claim, load, step save, resolve wait, park, finish, continue, end compensation, caller-transaction commit check) that queue on the writer's settlement lane are now grouped, up to 16, into one BEGIN IMMEDIATE ... COMMIT, each in its own savepoint. Settlement permits went from 4 to 16. The abandon poll (AbandonReasonAsync) now reads a reader snapshot and takes the writer only to latch a due deadline. Reason: SQLite workflows ran at ~150-190 fsync'd commits/s, far below the performance budget.

Rules the change must keep (from docs/spec/24-workflows.md, docs/spec/20-sqlite.md and docs/plans/durable-workflows-plan.md "Performance is a release requirement": "Coalesce independent writes only where each result retains its own authority check, durable decision and replay answer"):
- A step result is durable before its value is returned to the caller.
- Ownership/fencing is checked per write; one write's refusal or error never affects the others in the group.
- Staged job completions stay atomic with their workflow finish.
- When the commit outcome is unknown, no step runs twice and no step is lost; each caller gets an answer under its own identity.
- Nothing answers a caller before its commit.

Review it adversarially for correctness: savepoint handling and broken-connection paths, the commit-failure and lost-reply paths, the one-time rerun of step saves, the decision time read per write, interaction with ordinary job writes and lease renewals on the same writer loop, the wider permit count, the reader-snapshot abandon check (can it miss a cancel or a due deadline, or latch twice?), and whether the three new tests in tests/Runwick.Sqlite.Tests/SqliteWorkflowGroupTests.cs really prove what they claim.

Read code only. Do NOT build, run tests or run benchmarks: the host is running timing benchmarks.

Output: a list of findings, most severe first. For each: file:line, what is wrong, a concrete failure scenario, and a suggested fix. Say "no findings" if there are none. End with a one-line verdict: PASS or FAIL.
