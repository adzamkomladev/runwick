# Stage 7 Phase 1B: CHECK constraints on the add, claim and finish tables

Rule (user, 2026-12-05): drop a CHECK only when Runwick enforces its condition on every write path before the value reaches
the table (C# before the call, or the SQL function's own argument validation that refuses before the insert). Keep NOT NULL,
keys, and every CHECK the client does not enforce on all paths. When unsure, keep.

"Internal" below means the value is computed by the store functions themselves (state machine, counters, clocks, literals).
That is not client validation, so those checks stay.

Paths that write `jobs`, `job_payloads` and `job_generations`: `dispatch_one_v1`, `dispatch_group_v1`, `dispatch_v4`/`v5` and
`receive_outbox_v3`/`receive_outbox_group_v1` (via `rw_dispatch_core_v3`/`v4`), `materialize_occurrences_v4` (via
`rw_materialize_core_v1`), `materialize_schedule_group_v3` (via `rw_schedule_group_set_v1`), management dispatch
(`DispatchCoreAsync`), and manual retry/rerun (`PgStore.Controls.cs:220`, copies the previous generation's policy columns).
Every dispatch path gets its arguments from `DispatchArgs` (`src/Runwick.Postgres/Store/PgStore.Dispatch.cs:162`) or
`DispatchOneCall` (`:115`), so `p_invalid = InvalidDispatch(...)` (`:143`) and every SQL entry refuses a non-null
`p_invalid` before its first write (`0001_layout2.sql`: `dispatch_one_v1` :464, `dispatch_group_v1` :342,
`rw_dispatch_core_v3` :2680, `rw_dispatch_core_v4` :3051, `rw_schedule_group_set_v1` :4246).

## Dropped (7)

| Table | Check | Condition | Where the client enforces it |
|---|---|---|---|
| jobs | jobs_priority_ck | priority in low/medium/high | `src/Runwick/Dispatch/DispatchPreparer.cs:159` (dispatcher, management `ManagementSession.cs:1061`, schedule templates `ScheduleBuilder.cs:296`); imported envelopes (outbox) `src/Runwick/Serialization/PreparedEnvelopeCodec.cs:603`. Priority is never updated. |
| job_payloads | job_payloads_headers_ck | headers is an object with object `business` and `diagnostic` | Built by `Headers()` `PgStore.Dispatch.cs:260` on every path; the schedule-group SQL only adds a `schedule` key with `jsonb_set`. |
| job_generations | job_generations_max_executions_ck | 1..100 | `InvalidDispatch` `PgStore.Dispatch.cs:148` (also `PolicyBounds.Violation` `PayloadBounds.cs`, envelope import `PreparedEnvelopeCodec.cs:664`); retry/rerun copies the prior row. |
| job_generations | job_generations_max_unstarted_ck | 1..100 | same, `PgStore.Dispatch.cs:148` |
| job_generations | job_generations_timeout_ck | null or 1..2592000000 | same, `PgStore.Dispatch.cs:149` (`is < 1 or > ...` passes null) |
| job_generations | job_generations_retry_ck | object with backoff, evaluatorVersion, initialDelay, jitterKind, maximumDelay | `PolicyJson` `src/Runwick.Postgres/Store/PgStore.cs:247` always writes the five keys; values bounded by `ValidRetry` `PgStore.Dispatch.cs:152`; retry/rerun copies. |
| job_generations | job_generations_unstarted_retry_ck | same for unstarted_retry_policy | same |

## Kept

| Table | Check | Condition | Why kept |
|---|---|---|---|
| jobs | jobs_cancel_by_ck | cancel_requested_by null or 1..256 bytes | not enforced by client on all paths (management actor subject) |
| jobs | jobs_cancel_ck | cancel fields only with cancel_requested_at | internal |
| jobs | jobs_cancel_reason_ck | cancel_reason <= 512 bytes | not verified on all cancel paths: keep |
| jobs | jobs_detail_expired_ck | only terminal | internal |
| jobs | jobs_eligible_ms_ck | eligible_at ms-aligned | internal (ms_ceil/ms_floor in SQL) |
| jobs | jobs_execution_count_ck | 0 <= execution <= reservation | internal |
| jobs | jobs_generation_ck | >= 1 | internal |
| jobs | jobs_lease_ms_ck | lease ms-aligned | internal |
| jobs | jobs_ownership_ck | owner fields iff reserved/running | internal |
| jobs | jobs_payload_retained_ck | only terminal may drop payload | internal |
| jobs | jobs_payload_version_ck | >= 1 | not enforced by client (no explicit check found) |
| jobs | jobs_profile_version_ck | >= 1 | not enforced by client (no explicit check found) |
| jobs | jobs_reservation_count_ck | >= 0 | internal |
| jobs | jobs_revision_ck | >= 1 | internal |
| jobs | jobs_state_ck | state enum | internal |
| jobs | jobs_terminal_ck | terminal fields iff terminal | internal |
| jobs | jobs_terminal_reason_ck | reason matches state | internal |
| job_payloads | job_payloads_encoding_ck | = 1 | internal (literal) |
| job_payloads | job_payloads_size_ck | 2..1048576 bytes | upper bound enforced (`PayloadBounds.MaxPayloadBytes`), lower bound not found in client: keep |
| job_generations | job_generations_created_by_ck | null or 1..256 bytes | not enforced by client on all paths |
| job_generations | job_generations_generation_ck | >= 1 | internal |
| job_generations | job_generations_reason_ck | created_reason enum | internal (literals) |
| job_generations | job_generations_retry_version_ck | >= 1 | internal (defaults) |
| job_generations | job_generations_snapshot_version_ck | >= 1 | internal (default) |
| job_generations | job_generations_started_ck | 0..max_executions | internal |
| job_generations | job_generations_unstarted_ck | 0..max_unstarted | internal |
| storage_commands (+ both partitions) | class, decision, no_renew, not_after_ms, operation, operation_class_v2, result, retain, versions (10) | receipt shape | internal (receipt protocol; not_after not floored by every caller verified) |
| queue_events | queue_events_actor_ck, details_ck, kind_v5_ck, schema_version_ck (4) | event shape | internal |
| dispatch_keys | binding_ck, expires_ms_ck, fingerprint_version_ck, kind_ck (4) | key shape | internal |
| job_attempts | authorized, closed, disposition, elapsed, error, executed_outcome, execution_number, outcome, reason, reservation_number, retry (11) | attempt state machine | internal; outcome/error come from the worker but no single client check covers the combined conditions: keep |
| concurrency_scopes | capacity, fencing, fencing_kind, kind_v2, revision (5) | scope shape | internal / management-edited |
| concurrency_permits | fence_ck, lease_ms_ck (2) | permit shape | internal |
| rate_grants | rate_grants_revision_ck | >= 1 | internal |
| domains | rw_digest_length, rw_key_bytes, rw_key_no_control, rw_identifier_grammar, rw_job_name_grammar | value grammar | domains are shared by many tables and paths; not in scope |

Counts on the five add tables (jobs, job_generations, job_payloads, storage_commands, queue_events): 47 before, 40 after.
jobs 18 -> 17, job_generations 12 -> 7, job_payloads 3 -> 2, storage_commands 10 -> 10, queue_events 4 -> 4.

Applied to a throwaway database on bench-pg (`psql -1 -f 0001_layout2.sql`): applies cleanly; CHECKs on jobs,
job_generations and job_payloads total 26.
