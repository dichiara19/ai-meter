// What the coordinator sees of a job: a short line for lists, and the full report once it has ended. Both are meant to
// be read by a model, so they keep what helps judge the result (the evidence in activity, the complete change of a
// modify task) and leave out what the coordinator cannot act on.

import { join } from "node:path";

/**
 * A job in a few fields. The candidate carries managed for AI Meter's managed Pi, and shell when the plugin chose the
 * shell its commands ran through (git_bash or powershell on Windows, bash inside WSL); a task that runs no command says
 * nothing about shells.
 */
export function brief(job) {
  const shell = job.shell && job.shell !== "none" ? { shell: job.shell } : {};
  return {
    job_id: job.id,
    status: job.status,
    mode: job.mode,
    candidate: job.candidate ? { ...job.candidate, ...shell } : null,
    created_at: job.created_at,
    ended_at: job.ended_at || null,
    ...(job.ended_at ? { duration_seconds: secondsBetween(job.created_at, job.ended_at) } : {}),
    error: job.error || null,
  };
}

export function full(job, jobsFolder) {
  const report = { ...brief(job), workspace: job.workspace, client: job.client, from: job.from, timeout_seconds: job.timeout_seconds };
  if (job.coordinator) report.coordinator = job.coordinator;
  if (job.client_request_id) report.client_request_id = job.client_request_id;
  if (job.reused) report.reused = true;   // An earlier call with the same client_request_id started this job.
  if (job.plan) report.plan = drewFrom(job);
  if (job.room) report.room = poolRoom(job);
  if (job.summary) {
    const { answer, answer_truncated, activity, plan_after, ...counters } = job.summary;
    report.answer = answer;
    if (answer_truncated) report.answer_truncated = true;
    if (activity) report.activity = activity;
    report.counters = counters;
  }
  if (job.warnings?.length) report.warnings = job.warnings;
  if (job.estimated) report.estimated = job.estimated;
  if (job.budget) report.budget = job.budget;
  if (job.best_effort_available) report.best_effort_available = job.best_effort_available;
  if (job.worktree) report.worktree = job.worktree;
  if (job.snapshot?.secrets_left_out?.length) report.secret_files_left_out = job.snapshot.secrets_left_out;
  if (job.snapshot?.left_behind) report.snapshot_left_behind = job.snapshot.path;
  if (job.skipped?.length) report.skipped = job.skipped;
  if (job.excluded) report.excluded = shortenExcluded(job.excluded);
  if (job.plans) report.plans = job.plans;
  if (job.runtimes) report.runtimes = job.runtimes;
  // A job saves runtimes only when no candidate could run: then the user may have a step to take. So may a job that
  // ran and whose key Cloudflare refused.
  const step = job.runtimes ? nextStep(job.runtimes) : refusedKeyStep(job);
  if (step) report.next_step = step;
  if (job.notes?.length) report.notes = job.notes;
  if (job.version) report.agent_version = job.version;
  if (job.release_error) report.release_error = job.release_error;
  if (job.dropped_lines) report.dropped_lines = job.dropped_lines;
  if (job.status !== "queued" && job.status !== "starting") report.logs = { events: join(jobsFolder, job.id, "events.jsonl"), stderr: join(jobsFolder, job.id, "stderr.txt") };
  return report;
}

/**
 * Where a plan task drew from (ADR 0003): the plan, the window that bound it and every window with the room left before
 * the task (when its lease was taken), the user's reserve and the reset, and, once it ended, the room after it, from
 * the agent's own events (Claude Code) or a fresh reading by AI Meter. The room after counts everything the account did
 * meanwhile, on any app or PC, so the difference is not this task's alone. Only the windows the task's model draws on.
 * The note says "not billed" only of a task that completed without a sign of billed usage.
 */
function drewFrom(job) {
  const plan = job.plan;
  const billed = job.summary?.billed || job.summary?.paid_request;
  const cost = billed ? "The agent showed usage billed past the " + plan.service + " plan, and was stopped: see counters.billed and error."
    : "Drawn from the " + plan.service + " plan's windows" + (job.status === "completed" ? ", not billed." : ".");
  return {
    service: plan.service,
    window: plan.binding_window,
    before: plan.windows,
    ...(job.plan_after ? { after: job.plan_after } : {}),
    note: cost + " The room after includes anything else this account used meanwhile." + readEarly(job),
  };
}

/**
 * The room of the free pool a task drew on, before it (when its lease was taken) and after it: the tightest limit the
 * service reports a count for (binding_limit, remaining out of limit) and, for a free tier, what is spendable.
 */
function poolRoom(job) {
  const { pool, before, after } = job.room;
  if (!before) return { pool, before: null, note: "The service does not report how much of this free pool is left." };
  return { pool, before, ...(after ? { after } : {}), note: "The room after includes anything else this account used meanwhile." + readEarly(job) };
}

const readEarly = (job) => (job.room_read_early ? " AI Meter's latest reading is older than the end of this task, so the room after may not count it." : "");

/**
 * list_candidates, without the per-model limit details the coordinator does not need to choose. Each candidate keeps
 * its context window and reply size, so the coordinator can pin a model by hand, and AI Meter's reason for its place
 * in the order (why). runtimes keeps runtimes.unsupported (from AI Meter's agent table), with a sentence to show for
 * each agent that cannot be used. A warning that every candidate of a pool carries is given once, on that pool in
 * pools, instead of on each candidate. plans says how every subscription plan stands, asked for or not, so that the
 * coordinator can always tell the user what room there is.
 */
export function candidates(found) {
  const all = [...found.candidates, ...(found.best_effort || [])];
  const pools = (found.pools || []).map((pool) => {
    const warnings = sharedWarnings(all.filter((c) => c.pool === pool.pool));
    return warnings.length ? { ...pool, warnings } : pool;
  });
  const onPool = new Map(pools.map((pool) => [pool.pool, pool.warnings || []]));
  const brief = (c) => {
    const warnings = (c.warnings || []).filter((warning) => !onPool.get(c.pool)?.includes(warning));
    return {
      service: c.service,
      model: c.model,
      runtime: c.runtime.name,
      where: c.runtime.where,
      ...(c.runtime.distro ? { distro: c.runtime.distro } : {}),
      ...(c.runtime.managed ? { managed: true } : {}),
      pool: c.pool,
      context_tokens: c.limits?.per_request?.context_tokens?.value ?? c.estimated?.context_tokens ?? null,
      max_output_tokens: c.limits?.per_request?.max_output_tokens?.value ?? c.estimated?.max_output_tokens ?? null,
      ...(c.efforts ? { efforts: c.efforts } : {}),
      ...(c.rank?.why ? { why: c.rank.why } : {}),
      ...(c.billing ? { billing: c.billing } : {}),
      ...(c.local ? { local: { server: c.local.server, unverified: c.local.unverified } } : {}),
      ...(c.plan ? { plan: { windows: c.plan.windows, binding_window: c.plan.binding_window, expiring: c.plan.expiring } } : {}),
      ...(warnings.length ? { warnings } : {}),
      ...(c.estimated ? { estimated: c.estimated } : {}),
    };
  };
  const step = found.candidates.length || found.best_effort?.length ? null : nextStep(found.runtimes);
  return {
    candidates: found.candidates.map(brief),
    ...(found.best_effort ? { best_effort: found.best_effort.map(brief) } : {}),
    ...(found.best_effort_available ? { best_effort_available: found.best_effort_available } : {}),
    pools,
    ...(found.plans ? { plans: found.plans } : {}),
    excluded: shortenExcluded(found.excluded),
    runtimes: found.runtimes,
    ...(step ? { next_step: step } : {}),
  };
}

const SETTINGS = "AI Meter › Settings › MCP › Delegation agent";

/**
 * The next step for the user when no candidate could run (ADR 0005 decision 5), as one short sentence for the
 * coordinator to relay, or null when runtimes show none. From AI Meter's runtimes, the first that applies:
 *   1. no agent of the user's own was found and no managed copy is installed: AI Meter can set one up (inside WSL when
 *      there is WSL, running or stopped, else on Windows);
 *   2. a managed copy is installed but holds no key: tick a service's key;
 *   3. the copy inside WSL is installed but cannot be reached: start WSL.
 * A PC without WSL or Git for Windows that has the Windows copy is not a problem (PowerShell is used): nothing is said.
 * Only the user installs or sets up anything, in AI Meter's Settings; the sentence never asks the coordinator to.
 * Nothing when this AI Meter does not offer a managed copy (no runtimes.managed).
 */
export function nextStep(runtimes) {
  const copies = Array.isArray(runtimes?.managed) ? runtimes.managed : [];
  if (!copies.length) return null;
  const installed = copies.filter((copy) => copy.installed);
  const ownAgents = (runtimes.found || []).filter((agent) => !agent.managed);
  const where = (copy) => (copy.where === "wsl" ? "inside WSL" + (copy.distro ? " (" + copy.distro + ")" : "") : "on Windows");
  const settings = (copy) => copy?.set_up_in || SETTINGS;

  if (!installed.length && !ownAgents.length) {
    const wsl = runtimes.environment?.wsl === "running" || runtimes.environment?.wsl === "stopped";
    const proposed = copies.find((copy) => copy.where === (wsl ? "wsl" : "windows")) || copies[0];
    return `No coding agent is set up on this PC for delegated tasks: the user can have AI Meter set up its own copy of Pi ${where(proposed)}, in ${settings(proposed)}.`;
  }
  const keyless = installed.find((copy) => !(copy.services || []).length);
  if (keyless) return `AI Meter's copy of Pi ${where(keyless)} holds no key yet: the user can tick a service's key for it in ${settings(keyless)}.`;
  const unreachable = installed.find((copy) => copy.where === "wsl" && copy.reachable === false);
  if (unreachable) return `AI Meter's copy of Pi ${where(unreachable)} cannot be reached: the user can start WSL${unreachable.distro ? " (" + unreachable.distro + ")" : ""}, then try again.`;
  return null;
}

/**
 * The next step when Cloudflare refused the task's model or key, or null for any other job. A Cloudflare token that
 * can read the account's usage, which is all AI Meter needs to show the neurons, cannot run a model unless it also
 * carries the Workers AI permission: Cloudflare then answers 401 or 403 with its code 10000 ("Authentication error"),
 * which reads as a wrong key although the key is right. The same answer comes for a token of another account, so the
 * sentence says "most likely". The key does not change when the token is edited, so nothing is to be done in AI Meter.
 */
export function refusedKeyStep(job) {
  if (job?.status !== "failed" || job.candidate?.service !== "cloudflare-workers-ai") return null;
  const error = String(job.error || "");
  // A model Cloudflare keeps for the Workers Paid plan (403, code 5035). AI Meter leaves out those Cloudflare's pricing
  // page names, but the page is read by hand: a newer one can still be offered, or pinned by the coordinator.
  if (/\b403\b/.test(error) && /"code"\s*:\s*5035\b/.test(error))
    return "Cloudflare offers this model only on the Workers Paid plan, and refused it at no cost. Choose another Cloudflare model, or another service; nothing is to be changed in AI Meter.";
  if (!/\b40[13]\b/.test(error) || !/"code"\s*:\s*10000\b/.test(error)) return null;
  return "Cloudflare refused the token for Workers AI: it most likely lacks the Workers AI permission, which reading the usage does not need. The user can add Account › Workers AI › Read to the token at https://dash.cloudflare.com/profile/api-tokens; the key stays the same, so nothing changes in AI Meter.";
}

/**
 * Exclusion reasons whose model names help the coordinator: it can pick one of those models after the user agrees
 * (free_tier_not_allowed), after a key is set up (runtime_has_no_key), with a smaller min_context, or explain the
 * agent's price (agent_lists_price). For the other reasons, such as price_not_confirmed or no_tools, nothing it can do
 * makes those models usable, so only their count is kept.
 */
const REASONS_WITH_MODELS = new Set([
  "free_tier_not_allowed", "runtime_has_no_key", "context_too_small", "output_too_small", "agent_lists_price",
  // A plan the user could allow, or whose room comes back at a reset.
  "plan_not_requested", "plan_off_in_settings", "plan_reserve",
]);

function shortenExcluded(excluded) {
  if (!Array.isArray(excluded)) return excluded;
  return excluded.map((group) => {
    if (REASONS_WITH_MODELS.has(group.reason) || !group.models) return group;
    const { models, ...rest } = group;
    return rest;
  });
}

/** The warnings every one of these candidates carries. */
function sharedWarnings(candidates) {
  if (!candidates.length) return [];
  return (candidates[0].warnings || []).filter((warning) => candidates.every((c) => (c.warnings || []).includes(warning)));
}

function secondsBetween(start, end) {
  const seconds = (Date.parse(end) - Date.parse(start)) / 1000;
  return Number.isFinite(seconds) ? Math.round(seconds * 10) / 10 : null;
}

const jsonBytes = (value) => Buffer.byteLength(JSON.stringify(value), "utf8");

/** Fields of a job report a coordinator needs to act on, whatever else is cut. */
const ESSENTIAL = ["job_id", "status", "mode", "candidate", "created_at", "ended_at", "duration_seconds", "error", "next", "wait_command", "reused", "client_request_id", "counters", "plan", "room", "next_step", "logs"];

/** A modify task's worktree in a few fields: where it is and the commands to review or discard it, with counts for the rest. */
function shortWorktree(worktree) {
  if (!worktree || typeof worktree !== "object") return worktree;
  const { files, commits, diff_stat, ...rest } = worktree;
  return {
    ...rest,
    ...(Array.isArray(files) ? { files: files.slice(0, 20), ...(files.length > 20 ? { more_files_left_out: files.length - 20 } : {}) } : {}),
    ...(Array.isArray(commits) ? { commits_count: commits.length } : {}),
    ...(typeof diff_stat === "string" ? { diff_stat: diff_stat.split("\n").slice(-1)[0] } : {}),
  };
}

/** A job report cut to what fits in limitBytes: verbose parts go first, then the answer is trimmed to the room left. */
function fitReport(report, limitBytes) {
  const out = { ...report };
  const fits = () => jsonBytes(out) <= limitBytes;
  for (const key of ["notes", "excluded", "runtimes", "estimated", "budget", "secret_files_left_out", "plans"]) {
    if (fits()) return out;
    if (out[key] !== undefined) {
      delete out[key];
      out.result_truncated = true;
    }
  }
  if (!fits() && Array.isArray(out.skipped)) {
    out.skipped_count = out.skipped.length;
    delete out.skipped;
    out.result_truncated = true;
  }
  if (!fits() && out.activity) {
    out.activity = { tool_calls: out.activity.tool_calls, failed_calls: out.activity.failed_calls, files_written: (out.activity.files_written || []).slice(0, 20), activity_truncated: true };
    out.result_truncated = true;
  }
  if (!fits() && out.worktree) {
    out.worktree = shortWorktree(out.worktree);
    out.result_truncated = true;
  }
  if (!fits() && typeof out.answer === "string") {
    out.result_truncated = true;
    out.answer_truncated = true;
    out.answer = trimToBytes(out.answer, Math.max(0, limitBytes - jsonBytes({ ...out, answer: "" }) - 16));
  }
  if (fits()) return out;
  // Still too large: only the essential fields, the worktree's location and commands, and as much answer as fits.
  const minimal = { result_truncated: true };
  for (const key of ESSENTIAL) if (out[key] !== undefined) minimal[key] = out[key];
  if (out.worktree) minimal.worktree = { path: out.worktree.path, branch: out.worktree.branch, review: out.worktree.review, discard: out.worktree.discard };
  if (typeof minimal.error === "string") minimal.error = trimToBytes(minimal.error, 600);
  if (typeof out.answer === "string") {
    minimal.answer_truncated = true;
    minimal.answer = trimToBytes(out.answer, Math.max(0, limitBytes - jsonBytes({ ...minimal, answer: "" }) - 16));
  }
  return minimal;
}

/**
 * Shorten an MCP tool result so its compact JSON stays within limitBytes, for hosts that cap inline MCP results
 * (Antigravity CLI cuts inline results near 10 KB, so the server targets 8 KB). Each report keeps the fields a
 * coordinator acts on and as much of its answer as fits; what was cut is marked (result_truncated), and the full report
 * stays in job.json beside logs.events. The result is guaranteed to fit, down to a last resort of ids and statuses.
 */
export function fitLimit(result, limitBytes = 8000) {
  if (!result || typeof result !== "object" || jsonBytes(result) <= limitBytes) return result;
  let out = structuredClone(result);
  const fits = () => jsonBytes(out) <= limitBytes;
  const note = "Shortened to fit the client's inline limit; the full report is in job.json beside logs.events.";

  if (Array.isArray(out.ended_jobs) && !fits()) {
    out.ended_jobs = out.ended_jobs.map(({ job_id, status }) => ({ job_id, status }));
  }
  if (typeof out.job_id === "string" && !fits()) {
    // The room left beside the list of other ended jobs, which stays outside the report being cut.
    const { ended_jobs, ended_jobs_note, ...own } = out;
    const beside = ended_jobs ? { ended_jobs, ended_jobs_note } : {};
    // Room is kept for the note that says where the full report is.
    out = { ...fitReport(own, Math.max(1000, limitBytes - jsonBytes(beside) - jsonBytes({ full_report_note: note }))), ...beside };
    if (out.result_truncated) out.full_report_note = note;
  }
  if (Array.isArray(out.ended) && out.ended.length && !fits()) {
    // Each ended job gets an equal share of the room, its answer included.
    const rest = jsonBytes({ ...out, ended: [] });
    const share = Math.max(600, Math.floor((limitBytes - rest - jsonBytes({ full_report_note: note, result_truncated: true })) / out.ended.length) - 8);
    out.ended = out.ended.map((item) => (item && typeof item === "object" ? fitReport(item, share) : item));
    out.result_truncated = true;
    out.full_report_note = note;
  }
  if (Array.isArray(out.candidates) && !fits()) {
    for (const list of [out.candidates, out.best_effort]) if (Array.isArray(list)) for (const item of list) delete item.why;
    for (const key of ["best_effort", "candidates"]) {
      if (fits() || !Array.isArray(out[key])) continue;
      const total = out[key].length;
      while (out[key].length > 1 && !fits()) out[key].pop();
      if (out[key].length < total) {
        out[key + "_truncated"] = total - out[key].length;
        out.result_truncated = true;
      }
    }
  }
  if (!fits() && Array.isArray(out.excluded)) {
    out.excluded = out.excluded.map(({ models, ...rest }) => rest);
    out.result_truncated = true;
  }
  if (!fits() && Array.isArray(out.plans)) {
    // The room, the reset and the status are what the user must always be able to hear; the rest can go.
    out.plans = out.plans.map(({ models, places, ...rest }) => rest);
    out.result_truncated = true;
  }
  if (fits()) return out;
  // Last resort: ids and statuses only, never more than the limit.
  const brief = (item) => (item && typeof item === "object" ? { job_id: item.job_id, status: item.status } : item);
  const last = { result_truncated: true, full_report_note: note };
  for (const key of ["job_id", "status", "next", "wait_command"]) if (out[key] !== undefined) last[key] = out[key];
  for (const key of ["ended", "running", "jobs", "ended_jobs"]) if (Array.isArray(out[key])) last[key] = out[key].map(brief);
  if (Array.isArray(out.candidates)) last.candidates_count = out.candidates.length;
  return jsonBytes(last) <= limitBytes ? last : { result_truncated: true, full_report_note: note, ...(out.job_id ? { job_id: out.job_id, status: out.status } : {}) };
}

/** Trim a string so its JSON-encoded UTF-8 size stays at or below maxBytes. */
function trimToBytes(text, maxBytes) {
  if (maxBytes <= 1) return "";
  let low = 0;
  let high = text.length;
  while (low < high) {
    const mid = (low + high + 1) >> 1;
    if (Buffer.byteLength(JSON.stringify(text.slice(0, mid) + "…"), "utf8") <= maxBytes) low = mid;
    else high = mid - 1;
  }
  return low > 0 ? text.slice(0, low) + "…" : "";
}
