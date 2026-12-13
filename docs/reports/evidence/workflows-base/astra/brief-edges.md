# Review brief: Runwick Workflows (719dbfc3 -> 2e9ba984)

You review one area of a new feature, durable workflows, added to Runwick (a .NET background-job library on PostgreSQL, SQLite and Redis). The checkout is at 2e9ba984; the base is 719dbfc3. Use `git diff 719dbfc3 2e9ba984 -- <paths>` and read the full files around the changes.

The rules the code must meet: docs/spec/24-workflows.md (normative), docs/plans/durable-workflows-plan.md (decisions), docs/plans/durable-workflows-test-plan.md (acceptance cases WF01–44).

Find real defects only: correctness, lost or duplicated effects, races, crash windows between writes, ownership/fencing gaps, permission or secret leaks, unbounded work on hot paths, spec violations, missing tests for risky paths. Skip style.

For each finding give: severity (high / medium / low), file:line, what goes wrong with a concrete sequence of events, and the smallest fix. Say how sure you are. If you find nothing serious in an area, say so plainly. Write in plain English. Do not edit files.
