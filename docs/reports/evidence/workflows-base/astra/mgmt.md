**I found several high-severity access and correctness defects. I would block release until they are addressed.**

Reviewed `v0.3.0` through `719dbfc3` against spec 24, the delivery plan and the acceptance cases. This was a static review. I did not edit files or run tests.

All paths below are relative to `src/`. Confidence is high unless stated otherwise.

## Standards — access and disclosure

| Severity | File and line | Finding and smallest fix |
|---|---|---|
| **High** | `Runwick/Management/ManagementSession.cs:1121,862` | **Job permissions can start workflows and disclose their inputs.** The checks exclude activation jobs but leave `WorkflowStartIntent` available to generic dispatch and payload reveal. Its handler starts the workflow with the supplied input. Refuse these management operations for start-intent jobs too, while preserving internal producers. |
| **High** | `Runwick/Management/ManagementSession.cs:851–862` | **Activation errors escape workflow permissions.** Attempt error reveal passes a null job ID, skipping the activation check. An orchestration exception is rethrown at `Workflows/WorkflowActivationHandler.cs:214` and its message and stack are stored by `Worker/JobPipeline.cs:327`. Resolve the attempt's owning job and reject generic activation disclosures. |
| **High** | `Runwick/Management/ManagementSession.cs:547,598–611` | **Audit visibility ignores queue scope.** A caller with `Audit.Read` and `Workflows.Read` on A receives workflow audit entries and statistics for B. Without workflow Read, filtering happens after pagination, so hidden rows still affect cursors and page sizes. Pass the authorized workflow queues into both store queries and filter before aggregation and pagination. Bind the audit cursor to that scope. |
| **High** | `Runwick.Dashboard/Pages/WorkflowPages.cs:267`, `Pages/OperationsPages.cs:215`, `ClientApp/pages/WorkflowRun.jsx:236` | **Operator reasons reach HTML, Inertia props and browser history.** A reveal or control records a sensitive reason. Both audit pages subsequently serialize the complete `AuditEntry`, and the run page explicitly renders its reason. Project workflow audit entries without `Reason` before serialization. Preserve the durable audit record. Violates §18.8. |
| **High** | `Runwick/Management/ManagementSession.Workflows.cs:580,589,884` | **Bulk authorization is application-wide in practice.** Bulk on A plus Read and Cancel on B permits bulk cancellation on B. Require `Workflows.Bulk` on each resolved target queue during preview and execution, alongside the action grant. Preserve hidden-target handling. |
| **High** | `Runwick/Management/ManagementSession.Workflows.cs:534–535,782–804` | **Edit-and-rerun checks Start on the wrong queue.** After the activation default changes from A to B, an operator authorized only on A can create a replacement run on B. `Workflows/WorkflowControl.cs:206` uses the current registry queue. Authorize the actual destination during preview and execution, or explicitly preserve the source queue. |
| **High** | `Runwick/Management/ManagementSession.Workflows.cs:517–519` | **Rerun and fork previews disclose hidden children.** The session returns `ImpactedChildren` unchanged. The PostgreSQL implementation, for example, includes child job and workflow IDs without checking the caller's access to them. Filter child references using the appropriate job or workflow grant before returning the preview. |
| **Medium** | `Runwick.Dashboard/Pages/WorkflowPages.cs:91–95` | A dashboard caller holding Start alone can create a run before the redirect checks readability. The subsequent page can be forbidden even though the mutation committed. Enforce the dashboard's Read requirement before executing the POST, as required by §18.1. |

## Spec — command integrity and operator actions

| Severity | File and line | Finding and smallest fix |
|---|---|---|
| **High** | `Runwick.Dashboard/Pages/WorkflowPages.cs:292–302`, `Runwick/Management/ManagementSession.Workflows.cs:729–735` | **Operator signals are not atomically bound to the displayed wait.** Another delivery can resolve the wait after validation. The store receives only the address and message, so the operator's signal can be buffered for a later wait. The dashboard also reports success for closed or retired dispositions. Carry the expected wait ID and revision into the atomic store transition, validate the address and type there, and surface refusals. |
| **High** | `Runwick.Dashboard/ClientApp/pages/Workflows.jsx:117` | **A lost start response can produce duplicate runs.** Without a business ID, the server derives one from the command ID. After a response is lost, pressing Start again generates a fresh ID through `lib.jsx:174`. Retain the original command ID for an unchanged submission until its outcome is resolved. |
| **High** | `Runwick.Dashboard/ClientApp/components/workflow.jsx:92–114` | **Polling can silently replace an operator's expected revision.** An operator opens a supply-result or retry dialog. Another operator changes the run, and polling updates `head.revision` and `head.generation` while preserving the original form. Submission uses the refreshed position without renewed confirmation. Capture the position when opening the dialog and invalidate the submission when it changes. |
| **High** | `Runwick.Dashboard/ClientApp/components/workflow.jsx:124` | **Default compensation cannot execute.** Leaving every target selected omits `steps`. The session supplies an empty list, which `Workflows/WorkflowControl.cs:219` rejects. A single eligible effect consequently cannot be compensated through this dialog. Always submit the selected IDs and enforce the 1–100 limit. |
| **Medium** | `Runwick.Dashboard/ClientApp/pages/Workflows.jsx:155,168` | **Bulk retry always lacks a step ID.** Preview can mark a run ready, but execution rejects it at `ManagementSession.Workflows.cs:777`. Require a failed-step selection for each retry and include it in both requests. |
| **Medium** | `Runwick/Management/ManagementSession.Workflows.cs:538–541` | Fork preview uses the in-place rerun preview. A live child or running source therefore blocks the dashboard fork even when the store permits that fork. Give preview the proposed action and calculate the corresponding blockers, as required by §13.5. |
| **Medium** | `Runwick/Management/ManagementSession.Workflows.cs:439–445` | Attribute lookup limits matches before applying queue visibility. Hidden matches can fill the limit and cause an authorized matching run to disappear. Apply the queue predicate inside the indexed attribute query before limiting results. |
| **Medium** | `Runwick/Management/ManagementSession.Workflows.cs:461–476` | The 50-child analysis limit counts only visible, retained children. A run with many hidden or expired children can consequently cause far more than 50 complete run reads. Bound attempted reads and resolve visibility from scoped summaries before fetching full histories. |
| **Medium** | `Runwick/Management/ManagementSession.Workflows.cs:353–365` | Step cursors omit the generation. A rerun between pages lets an old cursor retrieve a later generation's steps, which the dashboard merges into the old page. Include generation in the cursor binding and reset accumulated steps when it changes. |
| **Medium** | `Runwick/Management/ManagementSession.Workflows.cs:590–592` | The API rejects 101–200 bulk items because it shares the job limit of 100. Spec §17.3 permits 200 for workflow management. Introduce a separate workflow session limit and retain the documented CLI and dashboard limits. |

## CSRF, CLI and test coverage

**CSRF:** I found no missing antiforgery check in the workflow POST paths. The HTTP routes use the common management guard, and the dashboard routes use `DashboardControls.ReadAsync`, including lookup, preview and reveal. The reveal responses also inherit the no-store policy.

**CLI:** Workflow inputs, supplied results and signal payloads use files or stdin as intended. I found no serious additional CLI-specific defect. The CLI inherits the session and HTTP defects above.

The most important missing regression cases are:

- **WF14** — mixed queue grants, start-intent dispatch and disclosure, activation attempt errors, hidden child previews and scoped audit statistics.
- **WF15–17** — lost start responses without business IDs, concurrent wait resolution, polling while an action dialog is open, and secret-bearing audit reasons in initial HTML, partial responses and history.
- **WF32–35** — compensation with one target or all targets selected, bulk retry with explicit step IDs, and destination queue changes during edit-and-rerun.

**Summary:** Eight access and disclosure findings and nine command or workflow correctness findings. The most serious issues are the generic job permission paths, cross-queue authorization, and stale or duplicated operator effects.