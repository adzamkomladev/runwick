# Row 11 long run, head (58ab996, queue table settings) vs base (e59a98c), run 47586211318

Intel Xeon 6975P-C, one runner, 4 rounds of 30 minutes each per build, alternating. The CI report marks every round "incomplete"
because the store's full job count went over the management query budget at about 2.25 million rows (`fullCountError`); the live
states (pending, scheduled, reserved, running) were all 0 and the harness finished every inserted job, so the rounds are complete.
`ci/run.py` now falls back to those counts. Computed from `results.json`:

| Figure | Head median | Base median | Head/base | Per round |
|---|---:|---:|---:|---|
| Finished jobs/s, whole run | 1,272 | 1,251 | 1.017 | 1.012, 1.025, 1.031, 1.007 |
| Finished jobs/s, first 10% | 1,337 | 1,336 | 1.001 | 0.992, 1.039, 1.009, 0.968 |
| Finished jobs/s, last 10% | 1,282 | 1,182 | **1.085** | 1.084, 1.043, 1.084, 1.086 |
| p99 latency ms, last 10% | 1,352 | 1,337 | 1.012 | 0.878, 1.405, 0.875, 1.118 |
| jobs: most dead rows seen | 205,692 | 486,323 | 0.423 | |
| job_attempts: most dead rows seen | 353,420 | 535,233 | 0.660 | |
| jobs autovacuums | 29.5 | 19.0 | 1.553 | |
| job_attempts autovacuums | 27.0 | 16.5 | 1.636 | |
| jobs MB (table + index) | 1,572 | 1,591 | 0.988 | |
| job_attempts MB (table + index) | 1,893 | 1,870 | 1.012 | |
