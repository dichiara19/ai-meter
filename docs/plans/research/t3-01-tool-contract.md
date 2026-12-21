I've mapped T3 Code's delegation contract from the source, read at shallow clone `5d686d07`. There is no `delegate_task` polling loop: a finished child is pushed into the parent thread as a new queued user turn, and every tool result tells a running parent to stop and end its turn. I did not run the tests; the two quoted assertions were read, not executed.

Paths are relative to `/home/giuse/Project/_ref/t3code`. **Read** means seen in code, **Inferred** is my interpretation.

## 1. The tools, their inputs, outputs and errors

The tool definitions are in `apps/server/src/mcp/toolkits/orchestrator/tools.ts` and the schemas in `packages/contracts/src/orchestratorMcp.ts` (abbreviated `contracts:` below). Every tool uses `failureMode: "return"`. That means errors come back as a structured `OrchestratorMcpFailure {code, message}` rather than as a protocol error. There are 16 codes (`contracts:1207-1230`), including `provider_unavailable`, `model_unavailable`, `parent_not_active`, `task_not_found`, `task_not_cancellable`, `runtime_mode_escalation_denied`, `thread_not_sendable`, `invalid_request` and `orchestration_error`.

### `orchestrator_capabilities` (tools.ts:80-92; read-only, idempotent)

**Description:** "List providers, models, options, and runtime modes for `delegate_task`. Short list. `search` finds others. Any catalog model works."

**Input** (`contracts:738-750`), all optional:
- `environmentId`: a linked machine.
- `search`: up to 200 characters. It replaces the short list.
- `refresh`: re-probes the model catalogues.

**Output** (`contracts:911-929`):
- What the child inherits: `parentThreadId`, `inheritedProviderInstanceId`, `inheritedModel`, `inheritedOptions`.
- The caller's `runtimeMode` and `interactionMode`.
- `providers[]`, each with:
  - `providerInstanceId`, `driverKind`, `displayName`;
  - `models[]` with `{id, label?, options?: [{id, values[], default?}], favorite?}`;
  - `omittedModels?` and `runtimeModes?`;
  - `canRunChildTask` and `canRunCrossProviderChildTask`;
  - `constraints: string[]`.
- A `features` block.

**How the list is built** (`OrchestratorMcpService.ts:3165-3338`):
- Providers in an error or unauthenticated state are re-probed first (3209-3225).
- Model lists follow the user's hidden models and order, capped at 8 (`LISTED_MODEL_LIMIT`). The cap does not apply to Codex, Claude Agent and Muse, which list every current model (368-429).
- The inherited model, favourites and custom models are always kept in the list.
- Options carry only ids and allowed values. Labels are left out because they are interface copy (451-460); reasoning effort shows up here as an option.
- `constraints` are plain strings (555-580): no V2 adapter, unavailable, disabled, not installed, error status, or not authenticated.

### `delegate_task` (tools.ts:94-106; destructive, open-world; hidden from clients outside a thread)

**Description:** "Start one child agent with only `task`. No parent history. Separate checkout or PR per child: `isolation:'worktree'`. Keep `taskId` for `task_status` and `task_cancel`. No secrets in `task`."

**Input** (`contracts:194-225`):

| Field | Type and constraint | Notes |
|---|---|---|
| `task` | required, trimmed, at most 120,000 characters | The only context the child receives. |
| `target` | optional; also accepted as a JSON string | `providerInstanceId`, `driverKind` ("Prefer `providerInstanceId`"), `model`, `options` (array or `{id: value}` record; "Given values override inherited. [] or {} clears."), `environmentId`, `projectId` (121-151). |
| `title` | optional, at most 512 characters | |
| `role` | `implementation`, `research`, `review`, `design`, `test` or `general` | Prepends "Act as the {role} sub-agent for this task." (`delegatedTaskModes.ts:153-160`). |
| `isolation` | `shared` (default) or `worktree` | "new prepared checkout from the parent commit … Uncommitted edits stay out." |
| `mode` | `async` (default) or `wait` | "'wait' only if this turn needs the result. A question or approval ends the wait." |
| `timeoutMs` | number | Wait mode only, at most 45 seconds; "A timeout does not cancel the child." |
| `clientRequestId` | at most 256 characters | "Reuse it to retry the same call. A new call gets a new key." |
| `runtimeMode`, `interactionMode` | `inherit` or a mode | Anything broader than the parent's is rejected (`delegatedTaskModes.ts:40-91`). |

**What it does when called:**
- **Target resolution** (`OrchestratorMcpService.ts:1992-2154`):
  - Default provider: the parent's. Default model: the parent's on the same instance, otherwise the user's starred or top visible model (1973-1990).
  - An unknown model returns `model_unavailable` with a "Did you mean …" hint (432-449, 537-553).
  - Invalid options return `invalid_request` listing the valid ids and values (592-645).
  - On `provider_unavailable` or `model_unavailable`, it re-probes once and retries (1938-1967).
- **Parent run required:** the caller needs an active parent run, otherwise `parent_not_active` (3368-3380).
- **Worktree isolation** resolves the parent's HEAD commit (or the branch name if it still points there) as `baseRef` (3441-3487).
- **Dispatch** happens inside `uninterruptibleMask`, so a disconnecting caller cannot leave a half-created child (3491-3558).
- **Return value:** `async` returns `readTask` immediately; `wait` blocks in `awaitTask`.

**Result** (`OrchestratorMcpDelegateTaskResult`, `contracts:272-312`; `task_status` returns the same shape):
- Identity: `taskId`, `childThreadId` (or `remoteChild`), `link`, `childRunId`, `childNodeId`.
- State: `status` (queued, starting, running, waiting, completed, failed, cancelled, interrupted) and `workState` (`working`, `waiting_for_children` or `result_available`).
- Follow-up runs: `hasPendingChildRuns`, `latestTerminal*`.
- What actually ran: `providerInstanceId`, `model`, `executedModel` (the model the provider reported, which can differ), `options`.
- The result: `summary`, the final text, or null.
- Blockers: `hasPendingQuestion`, `pendingApproval`, `waitTimedOut`.
- `next?`, covered in section 2.

### `task_status` (tools.ts:108-121)

**Description:** "Do not call it on a running task before its completion wakes you … A finished turn with live child work is not done. `summary`: final result. Reading it marks it delivered."

- **Input:** `{taskId}`.
- **Side effect:** reading a terminal task records a `completion-delivery.acknowledge` (`OrchestratorMcpService.ts:2397-2430`).
- **Unknown or foreign id:** the error names the owning thread, or lists up to 10 open task ids on this thread (2159-2194).

### `task_cancel` (tools.ts:123-134)

- **Input:** `{taskId, reason? (at most 2,000 characters), clientRequestId?}`.
- **Output:** `status`, one of `cancel_requested`, `completed`, `failed`, `cancelled` or `interrupted` (`contracts:320-330`).
- **Effect:** stops the child thread, its descendants (after checking none was raised above the parent's modes), its queued turns and its PR watches, and disposes of the pending completion wake (3564-3783).
- **A finished task** keeps its result, but its thread is still stopped.

### `t3_thread_wait`, `t3_thread_send`, `t3_thread_read`, `t3_background_wait`

- **`t3_thread_wait`** (tools.ts:304-316; `contracts:667-701`):
  - Input: `{threadId, runId?, timeoutMs (default 30,000, max 45,000), untilDelegatedWorkSettled?, untilOutput?}`.
  - Output: `{status, timedOut, next?, resultRun?, output?, pendingQuestionRequestIds?}`.
  - Description: "On timeout, with `next` end your turn; without, call again."
- **`t3_thread_send`** (tools.ts:291-302; `contracts:633-665`):
  - Input: `message`, `mode` (`auto`, `queue`, `steer` or `restart`), `freshContext`, `outputSchema`, `clientRequestId`.
  - `outputSchema` is a JSON Schema the turn must return data against; the parent reads it back as `output` from the wait.
  - A send to a finished child thread starts a new task and returns its `taskId`.
  - Reusing a `clientRequestId` with a different message is refused (`OrchestratorMcpService.ts:4316-4331`).
- **`t3_thread_read`** (tools.ts:259-272):
  - Pages through a thread, newest first, with `messages` and `activity` views and a `textOffset` cursor for cut-off items.
  - Results are capped at 30,000 bytes because Claude Code moves MCP results over about 25k tokens into a file (`OrchestratorMcpService.ts:193-195`).
  - Reading a child's final result also marks it delivered.
- **`t3_background_wait`** (tools.ts:151-176):
  - Input: `{taskIds[1..20], waiting?, needsUserAction?}`. Output: `{matched, unmatched}`.
  - It keeps the thread "Working" for native background shells and Monitors; it does not apply to delegates.
  - It carries `anthropic/alwaysLoad: true`, because otherwise "agents that call this without loading guess `taskId`".

## 2. `next` and how results reach the parent

**The `next` text** (read, `contracts:260-262`):

> "Completion wakes this thread. Do not wait on it or poll it. Continue other work, and end your turn when none is left."

**When it is attached:**
- On every task result that is still running and still owed a wake. It is left out when `endsTaskWait` is true, i.e. the task is terminal, has a pending question or has a pending approval, and also when delivery was disposed (`OrchestratorMcpService.ts:716-722, 2393-2396`).
- On `t3_thread_wait` when it times out on a child the caller owns, unless the child is blocked on a live question: "A child waiting on a question or approval needs an answer, not a wake" (4361-4400).
- Confirmed by `OrchestratorMcpService.test.ts:1077-1109`.

**The push mechanism** (read):
1. `delegate_task` dispatches with `completionWake: input.mode === "wait" ? "settled_only" : "always"` (`OrchestratorMcpService.ts:3511-3514`).
2. When a child turn ends, `planDelegatedCompletionDelivery` (`orchestration-v2/Orchestrator.ts:17468-17647`) claims a delivery for the parent run's "cohort". Several children finishing together are batched into one wake message (17528-17571).
3. `ProviderContinuationService` (`ProviderContinuationService.ts:~200-216`) dispatches a server-created `message.dispatch` into the parent thread with `dispatchMode: queue_after_active` and a `delegatedCompletion` tag. In other words, a new user turn is queued after any active turn. An idle parent agent is started again.
4. **Wake text, default:** `delegatedCompletionWakeDetail` (`Orchestrator.ts:1152-1181`) inlines the results up to 16,000 bytes in total. Each label reads `Delegated task "title" [status] in child thread X (…abcd):\n<result>`. Results past the budget become "Use task_status with taskId … to read the result."
5. **Wake text, Codex:** Codex sets `prefersMessageReferences: true` (`CodexAdapter.ts:10091`), because compaction keeps user input verbatim. It receives only "Delegated task finished. Read the result with task_status {"taskId":…}" (`NotificationMailbox.ts:12-16, 49-58`).
6. **Delivery states:** pending, then claimed, then delivered or acknowledged, or disposed. Delivery is at least once, with message ids reused (`NotificationMailbox.ts:105-121`). Wakes are not sent when the parent is archived or deleted, when the task was cancelled, or for `settled_only` while the parent is still live.

**Wait mode** (`awaitTask`, 2435-2494):
- It blocks on the event streams of the parent and child (`TASK_WAKE_EVENTS`, 176-182), not on a timer, for at most 45 seconds.
- If it ends without a terminal result (timeout, or the tool call is cancelled), an uninterruptible finaliser upgrades the wake to `always`. A late result therefore still wakes the parent.

**Inferred:** the parent never has to call a tool to learn that a child finished. `task_status` only exists to read results that did not fit inline, or as the Codex reference form.

## 3. Which tools each session sees

**Per-tool visibility** comes from `McpSchema.EnabledWhen` predicates (`McpInvocationContext.ts:229-273`):
- `hiddenFromOutsideClients`: shown only to agent sessions inside a thread. Applies to `delegate_task`, `task_status`, `task_cancel`, `create_threads`, `request_secret` and `tool_search`.
- `hiddenFromThreads`: `t3_thread_force_stop` is only for the CLI or outside clients.
- `hiddenWithoutBackgroundWait`: needs the `background-wait` capability.
- `hiddenWhileLinksOff`: the environment-link tools.

**Deferred listing** (`McpToolExposure.ts`; `McpHttpServer.ts:1947-1973`). A client opts in with the `t3-tool-exposure` header:

| Mode | Who uses it | What it lists |
|---|---|---|
| `deferred` | clients that reload on `tools/list_changed` | `orchestrator_capabilities`, `delegate_task`, `task_status`, `tool_search`; a search adds matches for that session and announces `list_changed`. |
| `deferred-proxy` | Antigravity (`AntigravityAdapter.ts:410`), Kiro, fx, non-Claude ACP-registry agents | The same fixed set plus `tool_call({name, arguments})`; `tool_search` returns schemas. |
| no header | everything else (no list filter) | All tools except `tool_search`/`tool_call`. |

Proxy-mode search results are capped at 8,000 bytes because "Antigravity caps inline MCP tool results around 10 KB" (`McpToolExposure.ts:19-20, 116-141`). Search scores are simple: an exact name scores 100, a name substring 3, a description substring 1, with the top 10 returned. Only the listing is filtered; calls to unlisted tools are never blocked.

**Codex** registers the server twice (`CodexAdapter.ts:1890-1911`):
- `t3-code` with `t3_thread_wait` and `delegate_task` disabled.
- `t3-code-direct` with only those two, sent with the `t3-direct-tools: 1` header and `omit_tools_from: ["code_mode","deferred"]`.
- The reason given in the code comment: "Code Mode runs a blocking wait or delegate wait as a nested call, and the model keeps polling it."

**Short descriptions:**
- Each is one to three telegraphic sentences.
- Detail sits in per-field `description` annotations, which appear only in the schema.
- The advertised JSON Schema is rewritten (`advertisedJsonSchema.ts`): JSON-string fallbacks are hidden ("it invites stringified input"), non-string enums are dropped (Gemini rejects them), and Codex's hidden `maximum` is handled by clamping on decode (`contracts:401-413`).

## 4. The injected instructions

The text is in `packages/provider-core/src/server/orchestrationInstructions.ts:21-59`. It is split into sections because "Codex truncates entries over 4,000 bytes". Key lines, verbatim:

> "Ordinary coding tasks need no T3 tools."
> "Subagents: use your native tool when the child uses your provider, a model it offers and no settings beyond yours (Claude `Agent`, `run_in_background:false`; Codex `spawn_agent`, then wait). Use `delegate_task` for another provider's model (native types too), user-asked settings, children past native slots, a separate checkout (`isolation:"worktree"`), or `delegate_task` by name. Background agent: `delegate_task`, never a background `Agent`."
> "Call `orchestrator_capabilities` once per thread, before the first `delegate_task`. Again only after an error or a user-named provider change. Settings go in `target.options`. Provider or model unavailable: say so. Never switch unasked or fall back to native tools, Workflow or CLIs. Never make a child's checkout in the shell or in `task`."
> "Start a new `delegate_task` by default for reviews and re-checks. Include the original brief, prior findings and objections."
> "Give reviewers in separate worktrees a commit they can access or a patch…"
> "Follow a running delegate's `next`. Don't poll it (`task_status`, `sleep`, watchers, Monitor, ScheduleWakeup). Stop a delegate run you replace or no longer need with `task_cancel`, never `t3_thread_interrupt` on a `childThreadId`."
> "As a subagent or child, do the work yourself. Start no subagents unless your task says to."
> "T3 tools may load late. Try the name once before you call it absent."

**How each provider receives it:**

| Provider | Delivery | Where |
|---|---|---|
| Claude | `systemPrompt.append` on the `claude_code` preset, plus `CLAUDE_BACKGROUND_WAIT_INSTRUCTIONS` and the send-to-user block | `ClaudeAdapter.ts:2662-2675, 2876-2893` |
| Codex | `additionalContext` entries `t3_code_orchestration_01…`, each under 4,000 bytes because Codex truncates entries over 1,000 tokens (counted as bytes / 4) | `CodexDeveloperInstructions.ts:11, 43-66` |
| Antigravity and other ACP agents (no system field) | A `<t3_code_instructions>…</t3_code_instructions><user_request>…</user_request>` envelope on the first prompt, re-sent only when mode or tool availability changes; adds a deferred-proxy note and a terminal fallback (`acp-mcp-call delegate_task '{…"mode":"async","clientRequestId":"..."}'`) for agents that never expose MCP tools | `orchestrationInstructions.ts:94-149` |
| Cursor | Prompt envelope | `t3OrchestrationPrompt` |
| OpenCode | System prompt | `t3OrchestrationSystemPrompt` |
| Pi | Extension source; children get the `nativeSubagents=false` variant | not cited |

Echoed envelopes are stripped from displayed prompts (`orchestrationInstructions.ts:201-210`).

## 5. Quota and availability awareness

**What the agent sees:** health only. Availability shows up as `constraints`, `canRunChildTask` and `provider_unavailable` / `model_unavailable` errors, with one re-probe before refusing. Neither the capabilities result nor `delegate_task` carries any usage or quota signal (read: neither schema has one).

**What T3 does about the model choice:**
- It does not choose for quota. The default is the inherited model or the user's favourite. The instructions forbid switching provider or model unless the user asks.
- An automatic fallback when a usage window is exhausted, `resolveNewThreadModelSelection` (`packages/shared/src/usageLimits.ts:152`), exists but is used only by `t3_thread_launch` (`toolkits/project/handlers.ts:604`) and workflow agent threads. `delegate_task` does not use it.

**Server-side throttling** (read, `orchestration-v2/DelegateLaunches.ts:30-140, 352-395`):
- Child turn launches are gated per account or credential binding.
- On 429, overloaded or `usage_limit` failures, a pressure state machine reduces the number of concurrent launches and backs off (2-second base, maximum window 24).
- When an exhausted usage window is confirmed, launches are held until its `resetsAt`.
- **Inferred:** a child under quota pressure shows as `queued` or `starting` rather than failing, and the agent stays unaware.

## 6. Why the contract works well for models

These are inferences from the code and its comments:

1. **Push, not pull.** Completion arrives as a new turn, with the result inline. `next` gives an explicit "end your turn" instruction, and the instructions name every polling route to avoid (`sleep`, Monitor, ScheduleWakeup). Waits are capped at 45 seconds, so a blocking call can never strand the turn, and a wait that gives up turns into an async wake.
2. **Idempotency by construction.** `clientRequestId` maps to `stableCommandId(namespace, operation, key)` (`OrchestratorMcpService.ts:929-945`). Receipts replay the accepted command even if settings have since changed (`skipProjectEnablementFilter`, `skipAgentModeRefusal`, 3388-3396). The same key with a different payload is rejected, not silently dropped.
3. **Short descriptions, detail in the schema,** plus deferred listing. The model sees about four core tools until it searches. Size limits are set by what each host does: 8 KB for Antigravity results, 30 KB for Claude reads, 4 KB for Codex context entries.
4. **Recoverable errors.** Failures are returned as data, and each message says what to do next: "Did you mean …", the valid option ids, the open task ids, or "Use isolation "shared" …".
5. **One result shape for `delegate_task` and `task_status`.** It covers status, outcome, blockers and the executed model. `workState` separates a "turn finished" child from a "still has child work" one.
6. **Context isolation is stated in the description itself** ("No parent history", "No secrets in `task`"), and the instructions require reviewers to be given a brief, prior findings, and a commit or patch.
7. **Permission monotonicity.** A child can never get broader runtime or interaction modes than its parent, cancellation re-checks this down the tree, and agent-mode option picks require full access.
8. **Workarounds for specific hosts.** Codex gets a direct registration so Code Mode does not poll. Claude gets `alwaysLoad` on tools agents otherwise guess at. Inputs accept JSON-string objects (OpenCode). ACP agents get a terminal fallback.

**Takeaways for the cross-CLI design** (inferred):
- Copy the cohort-batched queued-turn wake and the `next` field.
- Claude Code, Codex CLI and Antigravity CLI have no T3-style "inject a turn into the parent" primitive, so the hardest part to copy is the push. Approximations:
  - a bounded blocking `wait` tool that returns `next: "end your turn"`;
  - host-native background notification, such as Claude's background-task completion.
- Exposing usage or quota in the capabilities result, which T3 does not do, would be an addition rather than a copy.