Workflow race sweeps — batch 2 rerun (c2b)
Worktree: /root/work/Spindle/.claude/worktrees/agent-ae84ebde11768ea89
Commit: 8615da56 (already built in Debug; nothing edited, committed or rebuilt)
Date: 2026-12-12 (UTC)
Logs: /tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/c2b-logs/

Setup
- Redis: rw-c2-redis on 127.0.0.1:56393 (redis:8.2, appendonly yes, appendfsync always,
  no-appendfsync-on-rewrite no, maxmemory-policy noeviction, aof-load-truncated no).
- Postgres: rw-c2-pg on 127.0.0.1:56493 (postgres:18, max_connections=500); pg_isready succeeded before any test.
- Every run: RUNWICK_TEST_REDIS=127.0.0.1:56393
  RUNWICK_TEST_PG="Host=127.0.0.1;Port=56493;Username=postgres;Password=***"
  RUNWICK_TEST_TEMPLATE=rw_template_c2, RUNWICK_TEST_STORES=<one store>, and
  dotnet test tests/Runwick.Contract.Tests --no-build -c Debug.
- Full sweeps use 100 seeds per theory (default).

Pinned-seed commands (one dotnet test per line, 25 runs: 25 passed, 0 failed)
 1. Sqlite   A_pause_racing_a_timer                                  seed 1  PASS (3 s)
 2. Sqlite   An_any_or_all_group_racing_its_members_and_its_park     seed 1  PASS (1 s)
 3. Sqlite   A_signal_racing_a_park                                  seed 1  PASS (1 s)
 4. Sqlite   A_cancel_racing_a_step_save                             seed 1  PASS (1 s)
 5. Sqlite   A_start_command_replay                                  seed 1  PASS (1 s)
 6. Sqlite   Two_operators_on_one_revision                           seed 1  PASS (1 s)
 7. Sqlite   A_signal_racing_a_timeout                               seed 1  PASS (3 s)
 8. Postgres An_any_or_all_group_racing_its_members_and_its_park     seed 4  PASS (3 s)
 9. Redis    An_any_or_all_group_racing_its_members_and_its_park     seed 7  PASS (1 s)
10. Redis    Two_operators_on_one_revision                           seed 6  PASS (1 s)
11. Sqlite   A_start_command_replay                                  seed 1  PASS (1 s)
12. Sqlite   A_start_command_replay                                  seed 2  PASS (1 s)
13. Sqlite   A_start_command_replay                                  seed 3  PASS (1 s)
14. Sqlite   A_start_command_replay                                  seed 4  PASS (1 s)
15. Sqlite   A_start_command_replay                                  seed 5  PASS (1 s)
16. Postgres A_start_command_replay                                  seed 1  PASS (3 s)
17. Postgres A_start_command_replay                                  seed 2  PASS (3 s)
18. Postgres A_start_command_replay                                  seed 3  PASS (3 s)
19. Postgres A_start_command_replay                                  seed 4  PASS (4 s)
20. Postgres A_start_command_replay                                  seed 5  PASS (3 s)
21. Redis    A_start_command_replay                                  seed 1  PASS (1 s)
22. Redis    A_start_command_replay                                  seed 2  PASS (1 s)
23. Redis    A_start_command_replay                                  seed 3  PASS (1 s)
24. Redis    A_start_command_replay                                  seed 4  PASS (1 s)
25. Redis    A_start_command_replay                                  seed 5  PASS (1 s)

Run 11 repeats the Sqlite / A_start_command_replay / seed 1 configuration of run 5 (the workflow
lists that theory both among the seven Sqlite theories and in the 1-to-5 seed range); it is reported
as a separate command, as run.

Full sweeps (7 theories x 100 seeds, one store after another)
- Sqlite:   passed 7, failed 0, skipped 0 (total 7), 8 m 46 s  (16:05:02–16:13:54 UTC)
- Postgres: passed 7, failed 0, skipped 0 (total 7), 9 m 59 s  (16:13:54–16:23:56 UTC)
- Redis:    passed 7, failed 0, skipped 0 (total 7), 11 m 30 s (16:23:56–16:35:31 UTC)
Logs: sweep-Sqlite.log, sweep-Postgres.log, sweep-Redis.log. Each log has no [FAIL] line and no
"Error Message:" block.

Failures
None in the pinned-seed commands and none in any of the three full sweeps, so there is nothing to
enumerate (theory, store, seed, step, message) and step 5 had no failing theory or seed to rerun.

Cleanup
- docker rm -f rw-c2-redis rw-c2-pg; no rw-c2-* containers remain (other batches' containers untouched).
- dotnet build-server shutdown completed (MSBuild and VB/C# compiler servers shut down).
- Worktree left unmodified (git status clean).
