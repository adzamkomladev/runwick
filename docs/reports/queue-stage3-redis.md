# Stage 3, Redis acceptance

27 November 2026 · Redis 8.2, AOF always, data on tmpfs · [Method](queue-stage3-harness.md) · [Raw screen results](evidence/stage3/redis/)

| Candidate | 1 caller, paired throughput ratio | 16 callers, paired throughput ratio | Commands/add at 16 callers, control → candidate | Redis CPU ms/add at 16 callers, control → candidate |
| --- | ---: | ---: | ---: | ---: |
| Direct UTF-8 JSON | 1.062 (0.946–1.129) | 0.965 (0.823–1.013) | 21.002 → 21.002 | 0.5325 → 0.5835 |
| Plain single dispatch | 0.986 (0.667–1.169) | 0.998 (0.721–1.185) | 21.002 → 20.002 | 0.5113 → 0.5165 |

Each workload had five alternating pairs with 12,000 jobs per run. All 40 runs passed the idle gate and reconciled all 480,000 job IDs and receipts. The full Redis suite passed 165 tests, including crash/replay, after the disposable test server was configured with the required AOF profile.

**Decision.** Keep both candidates off. Neither met the 1.30× gate at 16 callers. The plain-dispatch script saved one Redis command per add, and Redis CPU per add increased slightly at 16 callers. C2 and disk confirmation require a passing C1 screen.
