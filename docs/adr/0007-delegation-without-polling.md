# ADR 0007: Delegation without polling, in every coordinator, local models first

- **Status:** proposed. Merging its pull request accepts it.
- **Date:** 2026-12-21
- **Plan:** [docs/plans/t3-style-delegation.md](../plans/t3-style-delegation.md)
- **Keeps:** all of [ADR 0002](0002-delegation-through-coordinator-plugins.md) (the plugin runs the agents; AI Meter chooses and keeps the books) and [ADR 0003](0003-delegation-on-subscription-plans.md) (plans only with consent, never pay-as-you-go).

## Context

The maintainer delegates daily through T3 Code's `delegate_task` and finds it works very well. T3 Code was read for this decision at `pingdotgg/t3code@5d686d07` ([digests](../plans/research/)). Three of its traits stand out:
- **The parent never polls.** A child that ends puts a turn into the parent with the result inline. Every answer about a running child says `next`: do not wait, end your turn.
- **Retries are safe.** A `clientRequestId` makes a repeated call return the task it started.
- **The surface is small and host-aware.** Descriptions are short, and limits are set by what each host does.

T3 Code does not show the agent how much room a provider or model has.

The `ai-meter-delegate` plugin (0.3.0) is the opposite:
- it reports room and cost in detail;
- the coordinator follows a job with `delegate_result` calls of up to 50 s;
- a retried `delegate` starts a second job;
- it runs only inside Claude Code and Codex.

The maintainer also wants it in Antigravity CLI, and wants local models, which cost nothing, tried first.

A server added with `claude mcp add`, `codex mcp add` or `agy mcp add` does not own the coordinator's session, so it cannot put a turn into it as T3 Code does.

## Decision

1. **No polling.**
   - A report of a job still running carries `next`, one sentence saying what to do instead of asking again.
   - It also carries `wait_command`, a command (`delegate.mjs wait <job>`) that ends when the job does and prints its report.
   - Coordinators that wake when a background command ends are told to run it in the background: Claude Code and Antigravity CLI.
   - Others, Codex among them, are told to call `delegate_wait` once no other work is left. It waits up to 50 s and returns as soon as a job ends.
2. **Every answer shows the session's unread ends.**
   - A session is the Codex thread that made the call, or the server process for coordinators that do not name one. Its jobs carry the session's id.
   - Every answer lists, in `ended_jobs`, the session's jobs that ended and whose report the coordinator has not read.
   - A report of an ended job counts as read when a tool or the wait command returns it.
3. **Idempotent starts.**
   - `delegate` takes `client_request_id`.
   - The same key with the same task returns the job already started (`reused: true`). The same key with another task is refused.
   - The key is claimed with an exclusive file create before the job exists, so two racing calls start one job.
4. **The tool names stay.** `delegate`, `delegate_result`, `delegate_status`, `delegate_cancel` and `delegate_candidates` are a published contract. They gain fields; `delegate_wait` is added.
5. **Local models first.**
   - Every candidate states its `billing`: `local`, `free`, `free_tier` or `included_in_plan`.
   - The default order is:
     1. local models;
     2. free ones;
     3. plan room about to be lost at a reset;
     4. plan room within the reserve, with consent.

     This amends [ADR 0003](0003-delegation-on-subscription-plans.md) decision 5, which put a plan about to lose its room before free models. The maintainer chose free models first (2026-12-21); the expiring plan now leads the plans only.
   - A local candidate is a model a local server on this PC offers, called by an agent through a loopback address. Paid models with similar names on other providers never count as local.
   - The coordinator can still pin any allowed target.
6. **Each coordinator gets its own wiring, in its own part of the work.** Each part is checked against that CLI's sources and verified live:
   - Claude Code: plugin hooks and the MCP timeout. The tools are not marked `alwaysLoad`: the wait goes through Bash, and the mark would cost tokens in every session.
   - Codex: what its hooks allow, and a direct registration of the waiting tools if its Code Mode would wrap them.
   - Antigravity CLI: packaging, allow rules, results under about 8 KB; also as a child, with an event reader.
7. **Antigravity CLI as a child runs on the Google account's own quotas,** those of a Google AI plan or of the free tier (the maintainer allowed the free tier on 2026-12-22), never on an API key, a Google Cloud project or AI credits.
   - Every task starts with `useG1Credits` off. When the user's own setting is on, the candidate carries a warning (`plan_overage_on_in_agent`) and is not excluded: unlike Claude's extra usage, which belongs to the account, this setting can be turned off for one run.
8. **Every report says what the task drew on and how much was left before and after it,** for a plan and for a free pool whose service reports a count.
   - An unknown room is reported as unknown, and a reading older than the end of the task is marked as such.
9. **The room of every plan is always shown.** `list_candidates` and `delegate_candidates` give each subscription plan's windows, reserve and resets in `plans`, whether or not the request accepts plans, with what keeps a task from it. Seeing a plan never makes it a candidate: using it still takes the user's agreement.
10. **A task can ask for a reasoning effort.** Each candidate lists the `efforts` its agent and model take, from the agent's definition and its own model list. Any other level is refused, because the agents replace it without a word.

## Consequences

- **A coordinator that wakes on background commands sees ends as T3 Code's parent does, one step later.** The result arrives as a command's output, not as a turn written by the server.
- **A coordinator with no wake still waits in calls,** but only when it has nothing else to do, and never misses an end: the next call of any tool lists it.
- **A restarted coordinator loses its session's list** of unread ends. Its jobs and reports are still there for `delegate_status` and `delegate_result`.
- **Keys and delivery marks are local files** beside the jobs (`requests/`, a `delivered` file per job), removed with the jobs after seven days. Neither holds task text.
- **Rollback:** use plugin 0.3.0. AI Meter's added `billing` field is ignored by older plugins.

## Alternatives considered

- **T3 Code's tool names** (`delegate_task`, `task_status`). Rejected: they would break the published contract for no gain in behaviour.
- **MCP notifications** (`notifications/message`, resource updates). Clients do not show them to the model, according to T3 Code's own notes, so they cannot wake it.
- **A host hook alone,** for example Claude Code's `Stop` hook returning the results. It covers only Claude Code. It stays a candidate for the Claude Code part, on top of the waiter.
- **Owning the coordinator's session,** as T3 Code does. That is a different product.
