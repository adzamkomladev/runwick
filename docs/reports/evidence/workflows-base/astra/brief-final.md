# Final check brief: Runwick Workflows (570a00a6 -> 779498f9)

You reviewed this feature twice before. Your reports are in this folder: engine.md, postgres.md, sqlite.md, redis.md, mgmt.md and edges.md, then re-engine.md, re-sql.md, re-redis.md and re-mgmt.md.

Since your re-check, two more fix rounds landed:
- Round 2 fixed the re-check findings.
- Batch D made history reads bounded: a claim reads only metadata, and values are fetched on demand. It also chunked the oversized-detail purge, made the wait metrics exact, and guarded the new indexes with the plan guard.

The checkout is at 779498f9. See `git diff 570a00a6 779498f9`, and the Changes lines in docs/spec/24-workflows.md dated 2026-12-12 named "Astra re-check fixes, …" and "bounded history, …".

1. For each re-check finding in your area, say whether it is now fixed, partial or missing. The coders rejected engine item 10 case b (order of saved serial steps), with the reason in spec 24 §2.4; judge that reasoning. These were deferred on purpose:
   - re-engine 19 (edges recorded after a crash);
   - engine CPU when scanning the frontier on each delivery;
   - SQLite seeding a revision-4 job in the upgrade test;
   - a rehearsal against a real released binary;
   - broad Redis fault injection;
   - the atomic store-side wait binding for signals.
   Say whether any of them blocks a release.
2. Look for new defects that the last two rounds brought in, especially in the on-demand value reads (owner fencing, missing values, crash windows, replay correctness) and in the chunked purge.
3. End with a clear verdict: can this base go to the post-base phase (P0–P3), with the remaining items listed as known gaps? Or does something still block it?

Give each item a severity, file:line, a concrete sequence of events, the smallest fix and how sure you are. Write in plain English. Do not edit files.
