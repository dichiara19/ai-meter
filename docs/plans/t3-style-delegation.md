# Delegation modelled on T3 Code: findings and plan

- **Status:** agreed by the maintainer on 2026-12-21; parts 0 to 5 are on the branch. [ADR 0007](../adr/0007-delegation-without-polling.md) records what was decided. This document is the plan as it was written, before the work: *Where AI Meter stands* describes plugin 0.3.0.
- **Branch:** `feat/delegation-orchestrator`, from `main` at `398f3b0`.
- **Sources:** T3 Code at `pingdotgg/t3code@5d686d07` (MIT), read in three digests under [`research/`](research/):
  - [the tool contract](research/t3-01-tool-contract.md);
  - [how each provider is wired](research/t3-02-provider-wiring.md);
  - [the lifecycle of a delegated task](research/t3-03-task-lifecycle.md).

  Paths in this document without a prefix are in that repository.

## Goal

The `ai-meter-delegate` server should work as well as T3 Code's `delegate_task` inside the three coordinators the maintainer uses: Claude Code, Codex CLI and Antigravity CLI (`agy`). It should keep the one thing T3 Code does not have: every answer says how much room each candidate has, and what it costs. By default it prefers what costs nothing, in this order:
1. local models;
2. free models;
3. plan room about to be lost at a reset.

The coordinator may still choose otherwise within the existing consents.

## What makes T3 Code's delegation work

1. **The parent is woken.** A child that ends puts a server-written user message into the parent thread, queued after the active turn or steered into it, with the result inline up to 16 KB (`Orchestrator.ts:1152-1181`, `ProviderContinuationService.ts:200-220`).
   - Results that end while a wake is still unsent join it.
   - Delivery is a state machine (`pending → claimed → delivered | acknowledged | disposed`). Reading the result through `task_status` acknowledges it.
   - The parent never polls.
2. **`next` on every running result:** "Completion wakes this thread. Do not wait on it or poll it. Continue other work, and end your turn when none is left." (`packages/contracts/src/orchestratorMcp.ts:261`).
   - The injected instructions also name each way of polling to avoid: `task_status`, `sleep`, watchers, Monitor and ScheduleWakeup.
3. **Two wait modes.** `async` is the default. `wait` blocks for at most 45 s and is ended early by a question or approval. A `wait` that gives up turns into a wake, so a late result is never lost.
4. **Idempotency.** `clientRequestId` becomes the command id, and every child id derives from it. A retry returns the same task; the same key with a different payload is refused.
5. **Errors are data, each with what to do next:** "Did you mean …", the valid option ids, the open task ids.
6. **Small surface.** About four tools are listed until the agent searches. Descriptions are one to three telegraphic sentences, with detail in per-field schema descriptions. Some limits follow each host:
   - 8 KB results for Antigravity, which cuts inline results near 10 KB;
   - 30 KB reads for Claude Code, which moves results over about 25k tokens into a file;
   - context entries under 4 KB for Codex.
7. **One result shape** for `delegate_task` and `task_status`: status, `workState`, the model that actually ran (`executedModel`), blockers, `summary`. The summary is the child's last assistant message, not an LLM summary.
8. **Permissions only narrow.** A child never runs with broader modes than its parent; cancellation checks the whole subtree again.
9. **Workarounds for each host:**
   - Claude Code gets `_meta["anthropic/alwaysLoad"]` on the tools it must not defer, and a 65-minute MCP timeout.
   - Codex gets a second, direct registration of the waiting tools, because its Code Mode would wrap them and poll.
   - Antigravity gets a stray `toolSummary` argument stripped, and a `tool_search` plus `tool_call` proxy, because it freezes its toolbox per turn.
10. **Quota is handled on the server, not shown to the agent.** `DelegateLaunches` backs off per account on 429 or usage limits and holds launches until a reset. `orchestrator_capabilities` reports health only, never room. The agent picks the model, and T3 never falls back on its own.

## Where AI Meter stands (plugin 0.3.0)

| | T3 Code | `ai-meter-delegate` today |
|---|---|---|
| Coordinators | Every provider it hosts | Claude Code and Codex. Antigravity has no plugin |
| Children | Any provider and model in its catalogue | Pi and OpenCode on free models; Claude Code and Codex only on a plan, with consent, in WSL. Antigravity is `no_dispatch` |
| Local models | Through Pi like any other | Not a candidate. The maintainer's local Qwen4 behind llama-swap (`127.0.0.1:8800`) appears in neither `list_local_models` (only loaded models) nor `delegate_candidates` |
| End of a task | A wake turn, with the result inline | The coordinator calls `delegate_result` with `wait_seconds` (≤ 50) until the task ends |
| Hints | `next` on every result | None |
| Idempotency | `clientRequestId` | None: a retried `delegate` starts a second job |
| Isolation | `shared` or `worktree` from the parent's HEAD | `read_only` on a snapshot, or `modify` in a worktree from the last commit; never merged |
| Room and cost | Not shown | Shown: pool room, leases, plan windows and reserve, price per request, the guard against paid requests. This is AI Meter's own contribution, to keep |

## The gap that matters: waking the coordinator

A server added with `claude mcp add`, `codex mcp add` or `agy mcp add` does not own the session, so it cannot queue or steer a turn. Each coordinator has its own way to be woken. Each needs checking in that CLI's own sources (see the sessions below).

| Coordinator | Native wake (from T3's adapters) | Likely route for AI Meter |
|---|---|---|
| Claude Code | Background Bash, Monitor and background agents report back as `task_notification` and wake the session (`ClaudeAdapter.ts:4819-4848`). Hooks: `Stop`, `UserPromptSubmit`, `SessionStart`, `SubagentStart` | **A background waiter:** the agent runs `ai-meter-delegate wait <task>` in background Bash; it ends when the task does and prints the result, and Claude Code wakes. **The plugin's `Stop` hook:** while a task of this session has an undelivered result, it blocks the stop with the result as the reason. `SessionStart` adds the short instructions |
| Codex | The app-server has `turn/steer` and `turn/start`, but only for the client that owns it. Hooks exist (`hooks/list`, `codex_hooks`); a way for an outside process to resume a TUI turn was not found | To find in `openai/codex`: what Codex hooks can return, and whether a background process can wake a turn. **Fallback:** a bounded `wait` (≤ 45 s) that returns `next`, and a digest of ended tasks attached to every result of this server |
| Antigravity | Wakes on its own when a background command or timer ends (`AntigravityAdapter.ts:431-444`) | The same background waiter as Claude Code. Results kept under 8 KB, `toolSummary` accepted, an allow rule for headless runs |

The background waiter is the one piece shared by all three: a command that blocks until a task ends and prints a bounded result. Every coordinator can run it.

## Proposed contract (plugin 0.4.0)

The existing tool names are a public contract, so they stay. They gain T3's semantics:
- `delegate_candidates` becomes the capabilities tool. Each candidate gets `billing` (`local`, `free`, `free_tier`, `plan`) and its room now (`remaining_percent`, `resets_at`, `can_start_now`). There is one ordered list, with `why` for each place.
  - As built: the pool's room is in `pools`, as models share it, and a plan's in `plans`, which always lists every plan with its windows, reserve, resets and `status` (`ready`, `needs_agreement`, `unavailable` with the reason).
  - Antigravity, Claude Code and Codex appear with their models even when they cannot run, with the reason. This is where T3 shows only health and AI Meter shows room.
- `delegate`:
  - adds `client_request_id` (idempotent; the same key with another payload is refused) and `target` (`runtime`, `model`, `options` such as reasoning effort) beside the existing pins;
    - As built: no `target` object. `runtime`, `model` and `effort` are plain parameters like the pins, and each candidate lists the `efforts` it takes;
  - adds `mode: async | wait`, where `wait` is at most 45 s. `wait_seconds` keeps working;
    - As built: no `mode: wait`, a name `mode` already uses for `read_only` and `modify`. `wait_seconds` (at most 50) does the same;
  - returns `next` while the task runs.
- `delegate_result` takes T3's `task_status` role:
  - it returns the same shape as `delegate`, with `usage`: the pool's or plan's room before and after;
  - reading a finished result marks it delivered;
  - every result of the server also carries `ended_since_last_call`, the session's undelivered ends in short form.
  - As built: `ended_since_last_call` is named `ended_jobs`, and `usage` is `plan` for a subscription plan and `room` for a free pool.
- `delegate_wait` is new, and is also the background waiter's command (`ai-meter-delegate wait`). It waits on one or more tasks for at most 45 s through MCP, or without a limit from the shell. It returns `next` when it times out.
- `delegate_cancel` and `delegate_status` are unchanged.
  - As built: `delegate_status` lists the current session's jobs and counts the others; `all: true` lists them too.

**Default order:** local models, then free ones, then plan room about to be lost, then, only with consent, the plan within the reserve. Paid usage stays excluded (ADR 0003). The coordinator can pin any allowed target.

**Instructions:** a short block in T3's style, delivered by each host's own channel:
- Claude Code: the skill and a `SessionStart` hook;
- Codex: the plugin's skill;
- Antigravity: its skill or context file, to find out in its sources.

## Work plan

Each part lands as its own pull request of about 300 changed lines or fewer. Every part needs the review round in the maintainer's global instructions before it is pushed.

| # | Part | Where | Who |
|---|---|---|---|
| 0 | This document and [ADR 0007](../adr/0007-delegation-without-polling.md) for the contract above | here | Claude (this session) |
| 1 | **Shared core** in the plugin: `client_request_id`, `next`, delivery state and `ended_since_last_call`, `delegate_wait` and the `wait` command, `usage` in results | `plugins/ai-meter` | Claude Opus |
| 2 | **Local models as candidates** in AI Meter: a Pi provider whose `baseUrl` is on `127.0.0.1` or `localhost` is a candidate with `billing: local`; llama-swap's model list counts as available on demand, not only loaded models | `src/` (C#), `agents/pi.json` | Claude Opus |
| 3 | **Claude Code as coordinator:** plugin hooks (`Stop`, `SessionStart`), background waiter, `alwaysLoad`, MCP timeout, headless allow rules; live in WSL | `plugins/ai-meter` | Session with Opus 5.5 |
| 4 | **Codex as coordinator:** hooks and wake options from `openai/codex`, the direct registration of the waiting tools, tool timeouts, the plugin manifest; live | `plugins/ai-meter` | Session with GPT-6.3 Astra |
| 5 | **Antigravity as coordinator and as child:** packaging for agy (MCP entry, allow rules, skill), and `agents/antigravity.json` with a verified dispatch and an event reader in the plugin; live | `plugins/ai-meter`, `agents/` | Session with Gemini 4 Neon |

**What part 5 needs in the plugin.** This comes from a read by local Qwen4, checked against the code.
- Event readers are a registry in `scripts/lib/agents.mjs`: `READERS = { pi, opencode, claude, codex }`, with `canRead` and `readerFor` built on it.
- `scripts/lib/jobs.mjs` has no runtime names in its code: `choose()` skips any runtime without a reader, and `runAgent` uses `readerFor`.
- Adding `agy` as a child therefore needs three things:
  - an `AntigravityReader` for its headless event format;
  - its entry in `READERS`;
  - a `dispatch` section in `agents/antigravity.json`, which today has only `id`, `name`, `programs` and `folders`.
- The server sends no notifications today: `delegate_result` re-reads `job.json` every 500 ms for at most 50 s (`MAXIMUM_WAIT_SECONDS`, chosen because Codex gives an MCP call 60 s).

Parts 1 and 2 come first, because 3–5 build on the contract. Parts 3–5 touch different files and can run in parallel, each in its own worktree.

Each session starts by reading its CLI's sources:
- Codex: `openai/codex` (Apache-2.0).
- Antigravity: `google-antigravity/antigravity-cli`.
- Claude Code: `anthropics/claude-code`, which has no licence and holds mostly plugins and issues, plus the installed CLI and its documentation.

Narrow, self-contained reads go to the local Qwen4 (`pi`, `qwen4-locale/qwen4`), which costs nothing.

## Questions the maintainer answered (2026-12-21)

1. The tool names stay and are extended.
2. The order is local, free, plan about to reset, other plans with consent.
3. Parts 1 and 2 first in this worktree, then 3 to 5 in parallel.
4. Each session is a child of the main thread, in its own worktree.
