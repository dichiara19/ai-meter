## T3 Code `delegate_task`: server-side lifecycle (pingdotgg/t3code @ 5d686d07)

Everything below comes from reading the code unless it is marked **[inferred]**. Paths are relative to the repo root. Abbreviations: `Orch` = `apps/server/src/orchestration-v2/Orchestrator.ts`, `MCP` = `apps/server/src/mcp/OrchestratorMcpService.ts`, `C` = `packages/contracts/src/orchestrationV2.ts`.

### 1. Data model

**Overall shape.** A task is a row in the **parent** thread, `OrchestrationV2Subagent` with `origin: "app_owned"` (`C:1176-1225`). The child is an ordinary thread, so it has its own runs, messages and provider session. It is linked back to the parent by:
- `lineage = {parentThreadId, relationshipToParent: "subagent"}` and `forkedFrom = {type:"node", nodeId: taskId}` (`packages/provider-core/src/server/subagentProjection.ts:55-114`);
- `run.delegatedTaskId` on its runs (`C:~964`).

**Fields on the task row.**
- `childThreadId`, or `remoteChild` when the child runs on another machine.
- `prompt`, `title`, `modelSelection`, `executedModel`.
- `status`: one of `idle | pending | running | waiting | completed | failed | cancelled | interrupted`.
- `result` (text).
- `completionWake`: `"always"` or `"settled_only"`.
- `completionDelivery.state`: `pending → claimed → delivered`, or `acknowledged` / `disposed` (`C:858-875`).
- `cancelledRunId`.

**Wake bookkeeping on the parent run.** Each parent run carries `delegatedCompletion`, a "cohort" (`C:877-893`):
- `disposition`: `open`, `stopped` or `disposed`;
- `nextGeneration`;
- `delivery = {generation, messageId, taskIds[]}`, which is the one outstanding wake message.

Each wake message also carries `delegatedCompletion {parentRunId, generation, taskIds}` (`C:1755-1761`).

**Persistence.** It is all event-sourced:
- Commands are decided without I/O.
- `EventSink` commits events, projections, command receipts and outbox effects in one transaction (`docs/internals/01_architecture.md` "Durable intent").
- Table `orchestration_v2_projection_subagents` (`apps/server/src/persistence/Migrations/OrchestrationV2/Subagents.ts`).
- Partial indexes for recovery: migrations `079_…DelegatedRecoveryIndexes`, `101_…DelegatedTaskReadIndexes` and `167_…RemoteDelegatedTaskIndex`. They index `$.delegatedCompletion.delivery` and `$.delegatedTaskId` on runs.

**Idempotency.**
- `stableCommandId` is `command:mcp:<requestNamespace>:<operation>:<clientRequestId|uuid>` (`MCP:929-945, 3382-3388`). The namespace is scoped per provider session.
- All child ids (task node, child thread, first message, turn item) are *derived* from the commandId (`Orch:11651-11662`), so a retried request rebuilds the same records.
- `threadManagement.hasReceipt(commandId)` detects a replay. On a replay the worktree and enablement checks are skipped (`MCP:3388-3396, 3428-3441`).

### 2. Launch

**Admission checks.**
- The caller must have an active run owned by this MCP provider session, otherwise the call fails with `parent_not_active` (`MCP:3368-3380`).
- A background native subagent that outlives its run also counts (`Orch:11575-11589`).
- The child's modes may not be broader than the parent's. `runtime_mode_escalation_denied` is returned for runtime mode, and the same check applies to interaction mode (`apps/server/src/mcp/delegatedTaskModes.ts:37-97`).
- A `role` is prepended to the prompt (`delegatedTaskModes.ts:151-160`).
- The child gets **only `task`**, with no parent history. The tool description says this and warns "No secrets in task" (`apps/server/src/mcp/toolkits/orchestrator/tools.ts:94-96`).

**What the command commits.** The `delegated_task.request` decision (`Orch:11591-11856`) writes, in one transaction:
- the child thread (it copies the parent thread minus `delegatedFrom`, `handoff` and `group`, so it inherits project, worktree, branch and settings);
- the task node, task row and turn item on the parent;
- a `message.dispatch` into the child;
- a `subagent_spawn` context transfer.

If isolation is requested, the message uses `dispatchMode: defer_start` with a `workspaceStrategy`. The run then sits in `preparing` until `threadLaunch.prepareRun` finishes (`MCP:3543-3553`).

**Worktree isolation.**
- **Base ref.** It is the parent checkout's `HEAD` commit, or the parent's branch name if that branch still points at the same commit (`MCP:3441-3487`). The commit must also exist in the project root's repository, otherwise the call is refused. `startFromOrigin: false`, so there is no fetch. Uncommitted parent edits are not carried over.
- **Branch naming.**
  - A temporary `t3/<8 hex>` branch is created first (`packages/shared/src/git.ts:15, 124-132`; `ThreadLaunchService.ts:770-790`).
  - In parallel, an LLM generates a real branch name from the task text. The worktree's branch is renamed before the agent starts (`ThreadLaunchService.ts:739-807, 1075-1190`).
- **Location.** A managed worktrees directory (`apps/server/src/worktreesDirectory.ts`). Projects with several repositories get a "task folder" (`ThreadLaunchService.ts:957-1025`).
- **Order of steps.** Optional fetch, checkout, submodules, project setup script, then `prepared-run.release` (`ThreadLaunchService.ts:1204-1306`).
- **Cleanup on failure or cancel.** Worktree and branch are removed with `force` (`ThreadLaunchService.ts:1311-1411`). The run is moved to failed with a retry loop so it cannot stay `preparing` forever (`ThreadLaunchService.ts:1414-1491`).
- **Cleanup after success.** No eager removal. Cleanup is policy-driven: `worktreeAfterDays`, `worktreeSettledAfterDays`, `worktreeOnMerge`, `worktreeOnDelete`, `worktreeUnchanged` (`apps/server/src/storageCleanup.ts:147-152`).

**Concurrency** (`DelegateLaunches.ts`, `EffectWorker.ts`).
- **Shared lane.** Provider turn starts run in a `turns` effect lane with concurrency 20 and a hard cap of 64 (`EffectWorker.ts:1135-1142`). Delegate starts get a `launchSlot` with capacity `min(conc, cap) - 1` (`EffectWorker.ts:1187-1196`).
- **Reserved headroom.** When only one hard permit is free, the lane serves foreground work only. When two are free, it skips delegates whose provider is quota-blocked (`EffectWorker.ts:1163-1168`).
- **Who is admitted.** `launches.acquire` gates only threads that are delegated *and* whose run was started by an agent-created message (`ProviderTurnStartService.ts:3680-3705`).
- **Per-account queues.** Each queue is keyed by credential binding. A shared subscription login is one queue; API keys are separate (`DelegateLaunches.ts:402-452`).
- **Fairness.** Round-robin across parent threads: the oldest job per parent wins, and the sibling's turn moves behind other parents (`DelegateLaunches.ts:330-350, 722-729`).
- **Shared checkout.** Two launches into the same checkout path are serialised (`DelegateLaunches.ts:654, 335`).
- A permit is never held for the lifetime of a waiting parent (`DelegateLaunches.ts:31-33`).

**Environment and secrets.** The architecture puts provider credentials with the environment (server process), never the client (`01_architecture.md`). Secrets go through a separate `request_secret` tool. I did not find any per-child scrubbing of environment variables. **[not read in depth]**

### 3. While running

**Questions** (`DelegatedTaskQuestionReactor.ts`).
- It is a reactor over lifecycle events, serialised per parent thread with a `KeyedLock` (`:235-279`).
- When a child raises a `user_input` request, the parent is woken with a queued user message (`:35-62`). The message has a deterministic id, `message:delegated-task-question:<parent>:<requestId>`, so it is idempotent. Its text:

  > "Delegated task X is blocked on a question … Read it with t3_pending_request action read, threadId …, requestId … Answer it with action respond when the answer follows from the task or the user's instructions; otherwise ask the user …"

- The wake is skipped when a blocking `mode:"wait"` call is live, because that call returns the question itself (`:210-221`).
- When the parent run ends, the reactor catches up on missed questions (`:100-139`).
- When the question is answered, or the task settles, the queued wake is cancelled (`:141-191`).

**Approvals.**
- They are surfaced only as `pendingApproval` in `task_status` and `wait` results (`MCP:726-760`).
- A pending approval or question ends a wait (`endsTaskWait`, `MCP:716-722`).
- **[inferred]** Approvals are not pushed as wake messages; the user answers them in the child thread's UI.

**Progress.**
- There is no push. `task_status` / `readTask` (`MCP:2196-2433`) computes `status`, `workState` (`working | waiting_for_children | result_available`), `hasPendingChildRuns`, `hasPendingQuestion` and `executedModel`.
- Running results carry `next`: "Completion wakes this thread. Do not wait on it or poll it. Continue other work, and end your turn when none is left." (`packages/contracts/src/orchestratorMcp.ts:261-262`).

**Timeouts.**
- `mode:"wait"` blocks for at most 45 s, default 30 s (`apps/server/src/mcp/threadAccess.ts:390-391`).
- It watches a merged stream of five event types across parent and child (`MCP:176-182, 2584-2636`).
- A timeout does **not** cancel the child.
- I found no overall task timeout. Remote followers re-wait every 10 minutes (`apps/server/src/peer/RemoteDelegation.ts:66`).

### 4. Completion and delivery

**Trigger.**
- A child `run.updated` triggers `updateDelegatedParentTask` → `syncDelegatedParentTask`, under the **parent** lock (`Orch:19933-20032`).
- It retries with exponential backoff (capped at 30 s) for up to 1 h. After that, startup recovery takes over (`Orch:1183-1189`).

**When a task counts as finished.** `finalizeAppOwnedSubagentTask` (`Orch:17761-18094`) only settles a task when all of these hold:
- its run is terminal;
- it does not await its own children or background work (`RestartBackgroundNote.ts:453-475`);
- it is not awaiting a follow-up.

The task's state comes from the child run as follows: `rolled_back` → `cancelled`. A `completed` run of a cancelled or stopped task → `interrupted`.

**How the result is "summarised".** It is not summarised by an LLM. It is the child's **last non-empty assistant message** for the run (`subagentProjection.ts:321-416`):
- If the child failed, the result is the error message, followed by "Last assistant message before the run failed".
- If the run completed silently, the report is taken from the task's earlier runs.
- A provider stop-reason notice is appended.
- If the model that actually ran differs from the requested one, the text starts with "Requested model X; the provider reported running Y." (`:205-213`).

**What gets committed with the result.** In one write: the task row with its result, the node and turn item, a `subagent_result` context transfer, and the delivery plan. After that, a per-thread provider process is detached so it does not linger (`Orch:17651-17704`).

**Delivery plan** (`planDelegatedCompletionDelivery`, `Orch:17468-17647`). Cases in order:
1. The parent is archived or deleted, or the cohort is not `open` → `disposed`. No wake.
2. The task is `settled_only` and the parent run is still live → no wake. The blocking wait delivers instead. If the wait gives up (timeout or cancelled call), `delegated_task.wake-policy` upgrades the task to `always` (`MCP:2439-2494`).
3. A wake is already queued but not yet started → the task joins that wake. The message text is rewritten with the merged task list. This is **coalescing**.
4. A wake is already running → the task stays `pending`. The terminal of that wake reserves the next generation (`Orch:2573-2668, 18231-18427`).
5. Otherwise a new delivery is allocated (`generation`, `messageId`) and offered.

**How the parent is woken.** `ProviderContinuationService` dispatches a server-created user message into the parent: `message.dispatch` with `dispatchMode: queue_after_active` and `delegatedCompletion` set (`ProviderContinuationService.ts:200-220`). It is effectively a new user turn queued behind the active one.
- If the parent turn is running, the wake becomes a **steer** into the live turn, provided the provider supports non-tool-interrupting active steering and every task in it is `always` (`Orch:9241-9299`).
- A wake never interrupts or restarts a turn.

**Text the parent receives** (`delegatedCompletionWakeDetail`, `Orch:1152-1181`). One block per task:
- format: `Delegated task "title" [status] in child thread … (…abcd):\n<result>`;
- results are inlined up to 16,000 bytes in total;
- beyond that, `… Use task_status with taskId X to read the result.`

Providers that prefer references get a shorter form instead: "Delegated task finished. Read the result with task_status {taskId}" (`NotificationMailbox.ts:12-16, 49-61`).

**Acknowledgement.**
- Reading a terminal task through `task_status` dispatches `completion-delivery.acknowledge` (`MCP:2397-2430`).
- That removes the task from the pending wake. If no tasks remain in a queued wake, the queued wake run is cancelled (`Orch:4426-4642`).

**Parent busy or gone.**
- Busy: the wake is queued, or steered as above.
- Archived or deleted: the delivery is disposed.
- Provider instance disabled: the delivery is disposed (`ProviderContinuationService.ts:222-262`).
- Archiving a parent with running tasks is refused (`Orch:5495-5502`).
- If the wake run fails before the prompt landed, it is retried at 5 s, then 30 s. Usage-limit, permission and validation failures are not retried (`RestartBackgroundNote.ts:540-621`).
- If a provider drops an accepted steer unread (for example Claude's process exits), the task is reset from `delivered` to `pending` (`Orch:18434+`).
- If the continuation dispatch itself fails, it is re-offered with backoff 100 ms × 2ⁿ, capped at 5 s, keyed by `thread:parentRun:generation:messageId` (`ProviderContinuationService.ts:46-78, 337-358`).

### 5. Cancellation, failure, restart and pending background work

**`task_cancel`** (`MCP:3564-3750`).
- Before stopping anything, it rechecks that the caller's modes still cover the child and all of the child's descendants (`assertStoppable`, recursive).
- It disposes the completion delivery, sends `thread.stop` to the child, and stops delegated descendants (`stopDelegatedTasks`).
- It cancels the child's queued runs. Stop alone preserves those for Resume.
- The task row records `cancelledRunId`. A completed result from that run settles as `interrupted`, with no wake (`Orch:17983-17988`).
- Pending child questions tied to the result run are dismissed (`Orch:18184-18227`).

**Parent Stop.**
- Adds a `delegated-tasks.stop` outbox effect (`Orch:920-934`).
- Marks tasks `cancelled` / `disposed` (`Orch:949-961`).
- Sets the cohort to `stopped` (`Orch:4708-4841`).

**Restart.**
- Provider processes do not survive a server restart. Native subagents are ended as orphans, but app-owned delegations are left open: "the child settles them" (`ProviderRuntimeRecoveryService.ts:114-127, 326-330`).
- The child's own cut run is continued with "Continue where you left off… confirm it did not take effect…". The continuation chain is capped at 3 (`RestartContinuation.ts`).
- `recoverDelegatedTasks` (`Orch:20313-20427`) does three things:
  - requeues unread steers;
  - re-finalises every child that has a terminal result but no delivered result;
  - for every open delivery, finalises the terminal wake runs and re-offers the rest.
- Remote tasks have a follower with exponential backoff (2 s, capped at 5 min). After 3 defects the task fails, and open remote tasks are recovered on startup (`RemoteDelegation.ts:66-85, 1274`).

**Pending background work** (`packages/shared/src/orchestrationV2PendingBackgroundWork.ts`).
- Once the parent has no active run, any non-terminal `subagent` turn item becomes a pending task (`:290-395`). For app-owned items it is keyed by `taskId` (`:259-269`) and deduplicated per child thread.
- `backgroundWorkHoldsCompletion` (`:102-128`) holds the thread for these kinds:

  | Kind | Holds the thread? |
  |---|---|
  | `subagent`, `background_task` | always |
  | `command`, `monitor` | only when `awaited` |

- `subagentHoldsCompletion` also holds while a terminal task's delivery is `pending` or `claimed` (`subagentProjection.ts:418-429`). This closes the gap between "result published" and "wake scheduled".
- This is what keeps the parent shown as Working and blocks auto-settlement (`ThreadSettlementService.ts:226-247`). Delegated children auto-settle once the parent is done (`:412-449`).
- A blocking `delegate_task mode:"wait"` counts as "blocked on thread wait" rather than as active execution (`:57-88`).

### 6. Cost, quota, rate limits, models

`DelegateLaunches` is an adaptive per-account limiter. It never switches model or provider:
- It recognises pressure from codes `429`, `529`, `overloaded`, `rate_limit` and `serverOverloaded`, from `usage_limit` failures, or from a 429 text match (`:52-99`).
- It moves an account from `healthy` to `recovering`. The parallel-launch limit drops to the recent launches minus 2 (minimum 1), launches are spaced by `2000 ms / limit`, and the limit grows back by one per successful launch until it returns to healthy at 23 (`:101-141`).
- Quota holds (`resetAt`) block an account or a model until its usage window refills. They are reconciled with live usage probes, and released early by a new login or a credit redemption (`:216-269, 612-643`).
- Model-level holds are kept separately (`modelResets`).
- `quotaBlocks` feeds the effect lane so blocked delegates cannot use up the last slots (`:748-770`).

I found no automatic model fallback (none of the delegation files I read contain any fallback logic). The requested model is kept. `executedModel` is reported, and the result text notes when it differed. Usage-limit failures are resumed after the reset by `UsageLimitRecoveryWorker` / `usageLimitRecovery.ts`, which arms the resume up to 24 h after a reset. Model choice is the agent's, using `orchestrator_capabilities`.

### 7. Lessons for a standalone delegation server

**Worth copying.**
1. **Command id = idempotency key.** Derive every child id from `(caller session namespace, clientRequestId, operation)`. A retried `delegate` call then returns the same task, and a replay can skip expensive preflight such as worktree checks.
2. **An explicit delivery state machine per task.** `pending → claimed → delivered | acknowledged | disposed`, with *reading the result through status counting as acknowledgement*. That is what makes at-least-once delivery safe and avoids duplicate notifications.
3. **Coalescing.** Results that finish while a notification is still unsent join that notification. Inline results up to a byte budget; beyond it, return a pointer to `task_status`.
4. **Raw result, no LLM summary.** Use the child's last assistant message, plus failure text, the stop reason and an executed-model note. It is deterministic and cheap.
5. **Two wait modes.** `async` by default, plus a short bounded `wait` (≤45 s). A `wait` that times out upgrades the task to "notify on completion" instead of dropping it. A pending question or approval ends a wait early.
6. **Narrow-only permissions.** A child may never run above its parent's runtime or interaction mode. Recheck at cancel time as well.
7. **Worktree from the parent's committed HEAD, or a branch at that HEAD.** Use a temporary branch name and rename it later. Remove everything on a failed setup. Clean up successful worktrees by policy, not eagerly.
8. **Per-credential adaptive limiter** with parent-fair round-robin, and one start at a time per checkout. Hold a launch permit only until the provider *accepts* the turn, never for the task's lifetime.
9. **Durable recovery from committed state.** On startup, re-finalise terminal children whose result was not delivered, and re-offer open deliveries.
10. **Return a `next` hint on every running result** that tells the agent not to poll and to end its turn.

**What a server that cannot inject turns into the parent loses.**
- **The wake itself.** T3's core trick is the queued or steered user message (`queue_after_active` / `steer_active`). Without it, a finished task sits until the parent agent next calls a tool. Possible substitutes:
  - push a notification through MCP (`notifications/message`, or resource-updated subscriptions); clients mostly do not surface these to the model;
  - piggyback a "completed tasks" digest onto the response of *any* later tool call from that session;
  - have the agent call a long-poll `wait_any` tool before ending its turn;
  - use a host hook (for example Claude Code `Stop` / `UserPromptSubmit` hooks) to inject pending results. This is the closest equivalent to T3's wake.
- **"Working" status.** You cannot keep the host CLI showing it is busy. You can only expose a pending list that the agent or user reads.
- **Steering mid-turn and the rule "never interrupt a turn for a result".** These are not available.
- **Question routing.** Child questions cannot wake the parent. They need either a `pending_requests` tool the parent agent calls, or a human-facing channel.
- **Parent-liveness gating.** T3 checks for an active parent run and archived or stopped cohorts to dispose deliveries. A standalone server must approximate this with a session heartbeat or TTL and an explicit dispose on cancel.
- **Shared credentials and usage telemetry.** T3 reads live provider usage windows to release quota holds early. A standalone server needs its own source, such as a meter like AI Meter.