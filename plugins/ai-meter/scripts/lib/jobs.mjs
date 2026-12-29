// Delegated tasks as background jobs. start() records a job and hands it to a detached worker process, so the
// coordinator's call returns at once and the task survives the call. The worker (runJob) follows ADR 0002:
//   list_candidates -> describe_dispatch -> claim_capacity -> start the agent without a shell, task on stdin
//   -> read its events -> release_capacity with the outcome.
// It describes before claiming, so a lease is only taken for a candidate the plugin can actually start. For AI Meter's
// managed Pi (ADR 0004), shell.mjs chooses the shell its commands run through, recorded as job.shell, and secrets.mjs
// keeps its keys out of everything saved from the agent's output.
//
// Each job is a folder under the jobs folder (~/.aimeter/jobs, or AI_METER_JOBS): job.json (the state), task.txt,
// events.jsonl (the agent's output) and stderr.txt. A "cancel" file asks the worker to stop. A read-only task works
// in a snapshot next to the jobs folder, removed when the task ends; the worktrees of tasks that changed files live
// there too and are never removed by the plugin (workspace.mjs).
//
// Who owns what:
//   - The worker writes job.json while it lives. A job whose worker died is settled by the next coordinator call
//     that looks at it (wait, cancel): its agent is stopped, its snapshot removed, its lease released, and the
//     ended state saved, so it does not stay "running" on disk.
//   - The timeout covers the whole job, from the worker's start: choosing a candidate, starting and running the
//     agent. Cancelling and the timeout abort whatever is in progress, AI Meter's requests included; every request
//     to AI Meter has its own deadline too (meter.mjs), so releasing the lease cannot hold the end of a job.
//   - The worker owns the agent's process tree: on Linux the agent leads its own process group, which is signalled
//     as a whole when it is stopped and when it exits; on Windows taskkill /T ends the tree when the agent is stopped
//     (an agent started in WSL through wsl.exe included, as describe_dispatch says). Processes a Windows agent leaves
//     behind after exiting on its own are not tracked: that would need a Job Object.
//   - Output is bounded: lines, the event log and the error output have limits, past which the plugin drops lines,
//     stops the agent or cuts the log. At most MAXIMUM_ACTIVE_JOBS jobs run at once.
// Folders of ended jobs are removed a week later, when another job starts.

import { spawn, execFileSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { createWriteStream, existsSync, mkdirSync, readFileSync, readdirSync, renameSync, rmSync, statSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { canRead, readerFor, shortError, summarise } from "./agents.mjs";
import { place, ToolError, withMeter } from "./meter.mjs";
import { checkSignIn, cleanEnvironment, coordinatorService, environmentFor, knowsPolicy, planAgreedTo, planConsent, plansInPlay } from "./plan.mjs";
import { keysRevision, managedSecrets, mentions, redact, settledRevision, uncoveredKeyChange, union } from "./secrets.mjs";
import { shellFor } from "./shell.mjs";
import { createSnapshot, createWorktree, describeChanges, isInsideWsl, removeSnapshot, repositoryOf, workspaceInsideWsl } from "./workspace.mjs";

const ENDED = new Set(["completed", "failed", "cancelled", "timed_out"]);
const KEEP_DAYS = 7;
const ANSWER_LIMIT = 20000;
export const DEFAULT_TIMEOUT_SECONDS = 1200;
export const MAXIMUM_TIMEOUT_SECONDS = 7000;   // A lease lasts at most 7200 s, so one claim covers the whole task.
/** The reasoning efforts a task can ask for, weakest first, as AI Meter names them; a candidate lists those it takes. */
export const EFFORTS = ["minimal", "low", "medium", "high", "xhigh", "max"];
export const MAXIMUM_ACTIVE_JOBS = 4;   // Leases pace the services; this bounds the workers and agents on this PC.
const LINE_LIMIT_CHARACTERS = 4 * 1024 * 1024;
const EVENTS_LIMIT_BYTES = 64 * 1024 * 1024;
const STDERR_LIMIT_BYTES = 1024 * 1024;
const STDERR_HEAD_BYTES = 4096;
const OWN_PROCESS_GROUP = process.platform !== "win32";

export const root = () => process.env.AI_METER_JOBS || join(homedir(), ".aimeter", "jobs");
const worktrees = () => join(dirname(root()), "worktrees");
const snapshots = () => join(dirname(root()), "snapshots");
const requests = () => join(dirname(root()), "requests");
const folderOf = (id) => join(root(), id);
const deliveredFile = (id) => join(folderOf(id), "delivered");

export function load(id) {
  if (!/^[a-z0-9-]+$/.test(id || "")) throw new Error("Unknown job: " + id);
  const file = join(folderOf(id), "job.json");
  if (!existsSync(file)) throw new Error("Unknown job: " + id);
  return JSON.parse(readFileSync(file, "utf8"));
}

/**
 * Write a job's state. guard, in the worker, holds the managed copy's keys for this job (in memory only) and whether
 * any was found: the job is then saved redacted as a whole, so nothing it holds (answer, activity, a worktree's commit
 * subjects and file names, error messages, skipped reasons, notes) can carry a key into job.json, from which every
 * report is made. The job object itself is left as it is, apart from the warning managed_key_redacted.
 */
function save(job, guard = null) {
  const secrets = guard?.secrets || [];
  if (mentions(job, secrets)) guard.redacted = true;
  if (guard?.redacted) job.warnings = [...new Set([...(job.warnings || []), "managed_key_redacted"])];
  const file = join(folderOf(job.id), "job.json");
  writeFileSync(file + ".tmp", JSON.stringify(secrets.length ? redact(job, secrets) : job, null, 2));
  renameSync(file + ".tmp", file);
}

function alive(pid) {
  if (!pid) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return error.code === "EPERM";
  }
}

/** Why a job that has not ended has no worker any more, or null while it has one. */
function orphaned(job) {
  if (ENDED.has(job.status)) return null;
  if (job.worker_pid && !alive(job.worker_pid)) return "The worker stopped before the task ended.";
  if (job.status === "queued" && Date.now() - Date.parse(job.created_at) > 60000) return "The worker did not start.";
  return null;
}

/** A job as the coordinator sees it, without changing anything: a job without its worker is reported as failed. */
export function view(job) {
  const reason = orphaned(job);
  return reason ? { ...job, status: "failed", error: job.error || reason } : job;
}

/**
 * Close a job whose worker died: stop its agent, remove its snapshot, release its lease and save the end, as
 * endedAs ("failed", or "cancelled" when the coordinator cancelled it). Returns the job as the coordinator sees it.
 */
async function settle(id, endedAs = "failed") {
  const job = load(id);
  const reason = orphaned(job);
  if (!reason) return view(job);
  // An agent outlives its timeout only by accident; long after it, its pid may well be another process's.
  const agentCanStillRun = job.started_at && Date.now() - Date.parse(job.started_at) < (job.timeout_seconds + 600) * 1000;
  if (agentCanStillRun) stopProcess(job.agent_pid, null, true);
  if (job.snapshot) removeSnapshot(job.snapshot);
  if (job.lease_id && !job.released) {
    try {
      await release(job.lease_id, { outcome: endedAs, requests: 0 });
      job.released = true;
    } catch (error) {
      job.release_error = error.message;
    }
  }
  const ended = { ...job, status: endedAs, error: endedAs === "cancelled" ? null : job.error || reason, ended_at: new Date().toISOString() };
  // The worker may have saved its own end meanwhile; that one wins.
  if (!ENDED.has(load(id).status)) save(ended);
  return view(load(id));
}

/**
 * Record a job and start its worker. options: task, workspace, mode, client, timeout_seconds and optional pins;
 * session, the coordinating thread or server id, so that the jobs its coordinator started can be told apart; client_request_id, an
 * idempotency key: a call that repeats one returns the job the first call started (reused: true) instead of starting
 * another, and a call that reuses one for a different task is refused.
 */
export function start(options) {
  if (!options.task || !options.task.trim()) throw new Error("task is empty.");
  if (!options.workspace || !existsSync(options.workspace)) throw new Error("workspace must be an existing folder: " + options.workspace);
  const mode = options.mode || "read_only";
  if (mode !== "read_only" && mode !== "modify") throw new Error("mode must be read_only or modify.");
  if (options.effort && !EFFORTS.includes(options.effort)) throw new Error("effort must be one of " + EFFORTS.join(", ") + ".");
  const key = options.client_request_id ?? null;
  if (key !== null && (typeof key !== "string" || !key.trim() || key.length > 256)) throw new Error("client_request_id must be a non-empty string of at most 256 characters.");
  const repository = repositoryOf(options.workspace);
  // Judged on the repository's root and the workspace's real path too, so that "." or a mapped drive in a WSL share is
  // recognised however the caller spells it (the managed Pi works on Windows folders only).
  const insideWsl = workspaceInsideWsl(options.workspace, { top: repository });
  const timeout = Math.min(Math.max(Number(options.timeout_seconds) || DEFAULT_TIMEOUT_SECONDS, 5), MAXIMUM_TIMEOUT_SECONDS);
  const from = place();
  const request = {
    workspace: options.workspace,
    mode,
    timeout_seconds: timeout,
    wanted: {
      ...pick(options, ["service", "model", "effort", "runtime", "where", "distro", "min_context", "cost_policy"]),
      // true: only AI Meter's managed Pi (ADR 0004); false: only agents the user installed.
      ...(options.managed === undefined || options.managed === null || options.managed === "" ? {} : { managed: options.managed === true || options.managed === "true" }),
    },
    allow_best_effort: options.allow_best_effort === true || options.allow_best_effort === "true",
    allow_free_tier: options.allow_free_tier === true || options.allow_free_tier === "true",
    allow_plan: planConsent(options.allow_plan),
    // The service the coordinator runs on: AI Meter never offers its own plan. Said by the coordinator, or known from
    // the client that started the plugin (Claude Code, Codex).
    coordinator: coordinatorService(options.coordinator, options.client),
  };
  // What makes two calls the same task: everything the job is made from, the task text included.
  const fingerprint = key === null ? null : createHash("sha256").update(JSON.stringify({ task: options.task, ...request })).digest("hex");
  const earlier = key === null ? null : requested(key, fingerprint);
  if (earlier) return earlier;

  prune();
  const active = list(Infinity).filter((job) => !ENDED.has(job.status)).length;
  if (active >= MAXIMUM_ACTIVE_JOBS) throw new Error(`${active} delegated tasks are still running, the most this plugin runs at once. Wait for one to end, or cancel one.`);

  const id = "j" + Date.now().toString(36) + randomBytes(2).toString("hex");
  if (key !== null) {
    // Claimed before the job exists, with an exclusive create, so that two calls racing with one key start one job.
    const raced = claimRequest(key, fingerprint, id);
    if (raced) return raced;
  }
  mkdirSync(folderOf(id), { recursive: true });
  writeFileSync(join(folderOf(id), "task.txt"), options.task);
  const job = {
    id,
    status: "queued",
    created_at: new Date().toISOString(),
    client: options.client || "unknown",
    ...(options.session ? { session: options.session } : {}),
    ...(key === null ? {} : { client_request_id: key }),
    from,
    // An agent in another WSL distribution cannot be started from this one (choose skips it).
    ...(from === "wsl" && process.env.WSL_DISTRO_NAME ? { from_distro: process.env.WSL_DISTRO_NAME } : {}),
    ...(insideWsl ? { inside_wsl: true } : {}),
    ...request,
    skipped: [],
  };
  save(job);

  const script = join(dirname(fileURLToPath(import.meta.url)), "..", "delegate.mjs");
  // From here on the worker writes job.json; it records its own pid.
  const worker = spawn(process.execPath, [script, "run-job", id], { detached: true, stdio: "ignore", windowsHide: true });
  worker.unref();
  return { ...job, worker_pid: worker.pid };
}

/** The latest jobs, newest first. */
export function list(limit = 20) {
  if (!existsSync(root())) return [];
  return readdirSync(root())
    .filter((name) => existsSync(join(folderOf(name), "job.json")))
    .map((name) => view(load(name)))
    .sort((a, b) => b.created_at.localeCompare(a.created_at))
    .slice(0, limit);
}

const requestFile = (key) => join(requests(), createHash("sha256").update(key).digest("hex") + ".json");

/**
 * The job an earlier call with this idempotency key started, marked reused, or null when the key is new. A claim whose
 * job has not appeared yet belongs to a call still starting it: it is waited for a few seconds and never taken over
 * while the process that made it lives, since that call may still publish its job (a second start would run the task
 * twice). Only a claim whose owner has exited without publishing is given up, so the key can be used again, and only one
 * of the calls that find it so may remove it (giveUp): another could otherwise remove the claim made in its place.
 * Throws when the key was used for a different task, or when its owner is still starting the job.
 */
function requested(key, fingerprint) {
  const file = requestFile(key);
  let claim = null;
  for (let attempt = 0; attempt < 25; attempt++) {
    if (!existsSync(file)) return null;
    claim = null;
    try {
      claim = JSON.parse(readFileSync(file, "utf8"));
    } catch {
      // Being written by a call racing this one.
    }
    if (claim && claim.fingerprint !== fingerprint) throw new Error(`client_request_id "${key}" was used for a different task (job ${claim.job_id}). A new task needs a new key.`);
    if (claim && existsSync(join(folderOf(claim.job_id), "job.json"))) return { ...view(load(claim.job_id)), reused: true };
    sleepSync(200);
  }
  // A claim never readable is one whose writer died mid-write only once it is old; until then it may still be written.
  const written = statSync(file, { throwIfNoEntry: false })?.mtimeMs;
  if (written === undefined) return null;
  const abandoned = claim ? !alive(claim.owner_pid) : Date.now() - written > 60000;
  // An owner that has exited publishes nothing more: a job seen now is the last word.
  if (abandoned && claim && existsSync(join(folderOf(claim.job_id), "job.json"))) return { ...view(load(claim.job_id)), reused: true };
  if (!abandoned || !giveUp(file, claim ? claim.job_id : "unreadable-" + Math.trunc(written))) {
    throw new Error(`client_request_id "${key}" belongs to a call that is still starting its job. Try again with the same key.`);
  }
  return null;
}

/**
 * Remove an abandoned claim, once: the exclusive create of a mark named after that claim picks the call that may. False
 * for the others, whose copy of the claim is out of date by the time they could act on it. The marks go with the claims (prune).
 */
function giveUp(file, claimed) {
  try {
    writeFileSync(file + "." + claimed + ".abandoned", String(process.pid), { flag: "wx" });
  } catch (error) {
    if (error.code === "EEXIST") return false;
    throw error;
  }
  rmSync(file, { force: true });
  return true;
}

/** Claim an idempotency key for job id. null once claimed; the earlier job when another call holds the key. */
function claimRequest(key, fingerprint, id) {
  mkdirSync(requests(), { recursive: true });
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      writeFileSync(requestFile(key), JSON.stringify({ job_id: id, fingerprint, owner_pid: process.pid }), { flag: "wx" });
      return null;
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
    }
    const earlier = requested(key, fingerprint);
    if (earlier) return earlier;
  }
  throw new Error(`client_request_id "${key}" is being used by another call. Try again.`);
}

/** Record that a job's ended report reached the coordinator. A file of its own: the worker may still save job.json. */
export function markDelivered(id) {
  if (!existsSync(deliveredFile(id))) writeFileSync(deliveredFile(id), new Date().toISOString());
}

/** Whether a job's ended report reached the coordinator. */
export const isDelivered = (id) => existsSync(deliveredFile(id));

/** Unread ends in one session, newest first. A Stop hook can also remind the coordinator of running jobs. */
export function undelivered(session, { includeRunning = false } = {}) {
  if (!session) return [];
  return list(Infinity).filter((job) => job.session === session && (includeRunning || ENDED.has(job.status)) && !isDelivered(job.id));
}

export const hasEnded = (job) => ENDED.has(job.status);

/**
 * Wait up to waitSeconds for any of these jobs to end, then return them all, settled as wait() does. Each id is
 * checked once before waiting, so an unknown id fails at once.
 */
export async function waitAny(ids, waitSeconds = 0) {
  const deadline = Date.now() + Math.max(0, waitSeconds) * 1000;
  let found = await Promise.all(ids.map((id) => settle(id)));
  while (!found.some(hasEnded) && Date.now() < deadline) {
    await sleep(500);
    found = await Promise.all(ids.map((id) => settle(id)));
  }
  return found;
}

/** Wait up to waitSeconds for a job to end, then return it. A job whose worker died is settled here. */
export async function wait(id, waitSeconds = 0, endedAs = "failed") {
  const deadline = Date.now() + Math.max(0, waitSeconds) * 1000;
  let job = await settle(id, endedAs);
  while (!ENDED.has(job.status) && Date.now() < deadline) {
    await sleep(500);
    job = await settle(id, endedAs);
  }
  return job;
}

/**
 * Ask a job's worker to stop and wait for it, up to 15 s. A job with no worker left is closed here, as cancelled.
 * A worker still alive after 15 s is left to end on its own; the job is returned as it is.
 */
export async function cancel(id) {
  const job = await settle(id, "cancelled");
  if (ENDED.has(job.status)) return job;
  writeFileSync(join(folderOf(id), "cancel"), "");
  return wait(id, 15, "cancelled");
}

/** Why the worker stopped a job: the reason travels as an AbortSignal's reason. */
class Stopped extends Error {
  constructor(why) {
    super(why === "cancelled" ? "Cancelled." : "Timed out.");
    this.why = why;
  }
}

/** The worker: run one job to its end. Every failure ends up in job.json, never as an unhandled error. */
export async function runJob(id) {
  const job = load(id);
  const task = readFileSync(join(folderOf(id), "task.txt"), "utf8");
  job.worker_pid = process.pid;
  job.status = "starting";
  save(job);

  const deadline = Date.now() + job.timeout_seconds * 1000;
  const control = new AbortController();
  // The managed copy's keys and their revision once a managed candidate is chosen, and, once the agent has ended,
  // withheld: why its output could not be checked for keys. Every later save, this function's included, goes by it.
  const guard = { secrets: [], revision: 0, redacted: false, withheld: null };
  const watch = setInterval(() => {
    if (existsSync(join(folderOf(id), "cancel"))) control.abort(new Stopped("cancelled"));
    else if (Date.now() > deadline) control.abort(new Stopped("timed_out"));
  }, 500);

  try {
    if (!job.from) throw new Error("Delegation needs Windows or WSL, where AI Meter runs.");
    const chosen = await choose(job, control.signal);
    if (!chosen) return;
    guard.secrets = chosen.secrets;
    guard.revision = chosen.revision;
    await runAgent(job, chosen, task, control.signal, guard);
  } catch (error) {
    const why = control.signal.aborted ? control.signal.reason.why : null;
    if (job.snapshot) removeSnapshot(job.snapshot);
    if (job.lease_id && !job.released) {
      try {
        await release(job.lease_id, { outcome: why || "failed", requests: 0 });
        job.released = true;
      } catch (releaseError) {
        job.release_error = releaseError.message;
      }
    }
    job.status = why || "failed";
    job.error = why === "cancelled" ? null : why === "timed_out" ? "Timed out before the agent started." : error.message;
    // After a failed key check, an error raised later could quote what the agent left behind: it is withheld too.
    if (guard.withheld) job.error = withheldError(guard.withheld);
    job.ended_at = new Date().toISOString();
    save(job, guard);
  } finally {
    clearInterval(watch);
  }
}

/**
 * Pick the first candidate in AI Meter's order that matches what the job asked for, whose events the plugin can read,
 * that this place can start, that AI Meter can describe for this place and whose pool grants a lease. A candidate
 * AI Meter refuses to describe (an error such as "no key of its own", or supported: false) is skipped with the
 * reason, not fatal to the job. Best-effort candidates (built on an agent's own model list, docs/MCP.md) come only
 * after every ordinary one, and only when the job allows them. Returns { candidate, plan, lease } or null after
 * failing the job; throws the signal's reason when the job is cancelled or times out meanwhile.
 */
async function choose(job, signal) {
  const wanted = job.wanted;
  // The folder is made only once a candidate is chosen, but describe_dispatch needs its path now.
  if (job.mode === "modify") {
    job.worktree = { path: join(worktrees(), job.id) };
    mkdirSync(worktrees(), { recursive: true });
  } else {
    job.snapshot = { path: join(snapshots(), job.id) };
  }
  const folder = (job.worktree || job.snapshot).path;

  return withMeter(async (meter) => {
    const found = await meter.call("list_candidates", {
      tools: true,
      // For the same model, AI Meter puts the agent in this place first: it starts without the wsl.exe hop.
      from: job.from,
      ...pick(wanted, ["service", "min_context", "cost_policy"]),
      ...(job.allow_best_effort ? { include_best_effort: true } : {}),
      ...(job.allow_free_tier ? { include_free_tier: true } : {}),
      ...(job.allow_plan ? { include_plan: true } : {}),
      ...(job.coordinator ? { coordinator: job.coordinator } : {}),
    });
    // Another plan than the one the user agreed to is not a candidate, even when theirs cannot take the task.
    const agreed = planAgreedTo(job.allow_plan, found);
    const matches = (c) =>
      (c.billing !== "included_in_plan" || c.service === agreed) && (!wanted.model || c.model === wanted.model) && (!wanted.runtime || c.runtime.name === wanted.runtime) && (!wanted.where || c.runtime.where === wanted.where) &&
      (!wanted.distro || c.runtime.distro === wanted.distro) && (wanted.managed === undefined || Boolean(c.runtime.managed) === wanted.managed);
    const matching = [
      ...found.candidates.filter(matches),
      ...(job.allow_best_effort ? (found.best_effort || []).filter(matches).map((c) => ({ ...c, bestEffort: true })) : []),
    ];
    // Agents replace an effort their model does not take without a word, so only candidates that list it are tried.
    const candidates = wanted.effort ? matching.filter((c) => c.efforts?.includes(wanted.effort)) : matching;
    const refusedPools = new Set();

    for (const c of candidates) {
      if (signal.aborted) throw signal.reason;
      // managed goes back to describe_dispatch, which then describes AI Meter's own copy of the agent (ADR 0004).
      const which = { service: c.service, model: c.model, runtime: c.runtime.name, where: c.runtime.where, ...pick(c.runtime, ["distro"]), ...(c.runtime.managed ? { managed: true } : {}) };
      if (refusedPools.has(c.pool)) continue;
      // AI Meter is asked about the snapshot or worktree, which is on Windows even for a repository in WSL; start() judged
      // the repository on every spelling of its path (inside_wsl), and the path as given is checked again here.
      // Only the Windows copy (ADR 0004): the copy inside WSL works on repositories in WSL and on Windows folders alike.
      if (which.managed && which.where === "windows" && (job.inside_wsl || isInsideWsl(job.workspace))) {
        job.skipped.push({ ...which, reason: "the managed Pi works on Windows folders only; this repository is inside WSL" });
        continue;
      }
      if (!canRead(which.runtime)) {
        job.skipped.push({ ...which, reason: "this plugin cannot read " + which.runtime + "'s output yet" });
        continue;
      }
      // describe_dispatch from WSL gives the agent's Linux path, which means something only in its own distribution.
      if (job.from_distro && which.where === "wsl" && which.distro && which.distro !== job.from_distro) {
        job.skipped.push({ ...which, reason: "it is in WSL distribution " + which.distro + ", and this plugin runs in " + job.from_distro + "; delegation does not cross distributions" });
        continue;
      }
      const onPlan = c.billing === "included_in_plan";
      const coordinator = onPlan && job.coordinator ? { coordinator: job.coordinator } : {};
      let plan;
      try {
        plan = await meter.call("describe_dispatch", { ...which, mode: job.mode, workspace: folder, from: job.from, ...pick(wanted, ["effort"]), ...coordinator });
      } catch (error) {
        if (!(error instanceof ToolError)) throw error;
        job.skipped.push({ ...which, reason: error.message });
        continue;
      }
      if (!plan.supported) {
        job.skipped.push({ ...which, reason: plan.reason });
        continue;
      }
      // Fail closed: an agent is never started with the full environment because its policy was not understood, and
      // the managed Pi never without a policy that keeps the coordinator's credentials from it.
      if (!knowsPolicy(plan.environment_policy)) {
        job.skipped.push({ ...which, reason: "AI Meter described an environment policy this plugin does not know (" + plan.environment_policy + "); update the plugin" });
        continue;
      }
      if (plan.managed && plan.environment_policy !== "no_credentials" && plan.environment_policy !== "clean") {
        job.skipped.push({ ...which, reason: "AI Meter did not describe an environment without credentials for the managed Pi" });
        continue;
      }
      // The managed copy's keys, read before anything is claimed: if they cannot be known, the answer could not be
      // kept free of them, so the candidate is not started (secrets.mjs).
      // The revision is read before the keys and, after the agent, after them (secrets.mjs says why); an odd count, a
      // change of the keys under way, is waited out for a couple of seconds.
      let secrets = [];
      let revision = 0;
      try {
        revision = await settledRevision(plan);
        secrets = managedSecrets(plan);
      } catch (error) {
        job.skipped.push({ ...which, reason: error.message });
        continue;
      }
      if (signal.aborted) throw signal.reason;
      // A plan agent must be signed in to its plan, checked with the environment it will start with (ADR 0003).
      if (onPlan || plan.billing === "included_in_plan") {
        if (plan.environment_policy !== "clean") {
          job.skipped.push({ ...which, reason: "AI Meter did not describe a clean environment for this plan agent" });
          continue;
        }
        const signedIn = await checkSignIn(plan.sign_in_check, cleanEnvironment(plan.environment));
        if (signal.aborted) throw signal.reason;
        if (!signedIn.ok) {
          job.skipped.push({ ...which, reason: signedIn.reason });
          continue;
        }
      }
      // managed: true names the managed copy in the claim too: AI Meter takes a call without it for the user's own agent.
      const lease = await meter.call("claim_capacity", {
        service: c.service, model: c.model, runtime: c.runtime.name, where: which.where, ...pick(which, ["distro"]), ...(which.managed ? { managed: true } : {}),
        client: job.client, ttl_seconds: job.timeout_seconds + 120, ...coordinator,
      });
      if (lease.refused) {
        refusedPools.add(c.pool);
        job.skipped.push({ ...which, reason: "pool " + c.pool + " has no room: " + (lease.headroom?.blocking?.reason || "full") });
        continue;
      }
      // The slot must be the one the agent will use: a local model's pool is its server, and the same model id can be
      // served on another port to an agent in another place or distribution.
      if (lease.pool && plan.pool && lease.pool !== plan.pool) {
        await meter.call("release_capacity", { lease_id: lease.lease_id, outcome: "cancelled", requests: 0 });
        job.skipped.push({ ...which, reason: "AI Meter leased pool " + lease.pool + " for a dispatch on pool " + plan.pool });
        continue;
      }
      // A free-tier model is priced: without a budget to stop at, the agent's first request would end the task.
      if ((c.warnings || []).includes("free_tier_budget") && !(lease.budget?.max_cost > 0)) {
        await meter.call("release_capacity", { lease_id: lease.lease_id, outcome: "cancelled", requests: 0 });
        job.skipped.push({ ...which, reason: "AI Meter granted no budget within the free allocation" });
        continue;
      }
      if (lease.budget) job.budget = lease.budget;
      if (lease.plan) job.plan = lease.plan;   // The plan's windows when the lease was taken: where the task draws from.
      // A free pool's room before the task (before is null when its service reports no count); a local model draws on none.
      if (lease.headroom) job.room = { pool: lease.pool, before: roomOf(lease.headroom) };
      job.candidate = { ...which, ...pick(wanted, ["effort"]), pool: c.pool, ...(c.bestEffort ? { best_effort: true } : {}), ...(c.billing ? { billing: c.billing } : {}) };
      if (c.estimated) job.estimated = c.estimated;
      job.lease_id = lease.lease_id;
      const warnings = [...new Set([...(c.warnings || []), ...(plan.warnings || [])])];
      if (warnings.length) job.warnings = warnings;
      save(job, { secrets, redacted: false });
      return { candidate: c, plan, lease, secrets, revision };
    }

    job.status = "failed";
    job.error = candidates.length ? "No candidate could be started; see skipped." : matching.length ? noEffort(wanted.effort, matching) : "No free candidate matches this task; see excluded.";
    const inPlay = plansInPlay(found);
    if (job.allow_plan === true && inPlay.length > 1) job.error += " allow_plan does not say which plan the user agreed to, so none was used: name it (" + inPlay.join(" or ") + ").";
    const offered = (found.plans || []).filter((p) => (p.status === "needs_agreement" || p.status === "ready") && p.service !== agreed).map((p) => p.service);
    if (offered.length) job.error += " With the user's agreement, named in allow_plan, it could run on a subscription plan with room: " + offered.join(", ") + "; see plans.";
    if (found.plans) job.plans = found.plans;
    if (!job.allow_best_effort && found.best_effort_available) job.best_effort_available = found.best_effort_available;
    job.excluded = found.excluded;
    job.runtimes = found.runtimes;
    job.ended_at = new Date().toISOString();
    save(job);
    return null;
  }, signal);
}

async function runAgent(job, chosen, task, signal, guard) {
  const { plan } = chosen;
  const folder = folderOf(job.id);

  if (job.worktree) job.worktree = createWorktree(job.workspace, job.id, job.worktree.path);
  else job.snapshot = createSnapshot(job.workspace, job.snapshot.path);
  if (job.snapshot?.secrets_left_out.length) job.warnings = [...(job.warnings || []), "secret_files_left_out"];
  if (job.worktree?.committed_secrets_visible) job.warnings = [...(job.warnings || []), "committed_secret_files_visible"];
  if (signal.aborted) throw signal.reason;

  const reader = readerFor(plan.runtime, job.id);   // The worktree or snapshot folder is named after the job.
  reader.allowance = chosen.lease.budget?.max_cost || 0;
  // Each event is redacted before the reader sees it, so that nothing cut from it later (answer, error, activity) can
  // keep part of a key known when it arrived; every save redacts the whole job again with the keys known by then.
  const withoutSecrets = (value) => {
    if (!mentions(value, guard.secrets)) return value;
    guard.redacted = true;
    return redact(value, guard.secrets);
  };
  // The policy AI Meter described: a plan agent gets a clean environment, so that no API key or base URL can make it
  // bill an API (ADR 0003); the managed Pi gets this process's environment without credentials (ADR 0004); choose()
  // already skipped any policy the plugin does not know. The managed Pi runs commands through the shell AI Meter bound
  // it to, never one Pi finds (shell.mjs).
  const policy = plan.environment_policy;
  const shell = shellFor(plan, environmentFor(policy, plan.environment));
  const child = spawn(plan.program, shell.arguments, {
    cwd: plan.working_directory || undefined,
    env: environmentFor(policy, { ...plan.environment, ...shell.environment }),
    stdio: ["pipe", "pipe", "pipe"],
    windowsHide: true,
    detached: OWN_PROCESS_GROUP,   // Its own process group, so that its children can be stopped with it.
  });
  // The shell commands run through (git_bash or powershell for the Windows copy, bash for the copy inside WSL); a task
  // that runs no command records none.
  if (shell.name && shell.name !== "none") job.shell = shell.name;
  job.agent_pid = child.pid;
  job.version = plan.version;
  job.notes = plan.notes;
  job.output = plan.output;
  job.status = "running";
  job.started_at = new Date().toISOString();
  save(job, guard);

  const events = createWriteStream(join(folder, "events.jsonl"));
  const errors = createWriteStream(join(folder, "stderr.txt"));
  let stopped = null;
  const stop = (why) => {
    if (stopped) return;
    stopped = why;
    stopProcess(child.pid, child);
  };
  const onAbort = () => stop(signal.reason.why);
  if (signal.aborted) onAbort();
  else signal.addEventListener("abort", onAbort, { once: true });

  // One event per line. A line longer than the limit is dropped up to its newline, and counted.
  let pending = "";
  let dropping = false;
  let eventBytes = 0;
  const readLine = (text) => {
    const line = text.trim();
    if (!line) return;
    try {
      reader.feed(withoutSecrets(JSON.parse(line)));
    } catch {
      // Not an event: kept in events.jsonl only.
    }
    if (reader.paid) stop("paid");   // The first request priced above zero, or past a free tier's budget, ends the task.
  };
  child.stdout.setEncoding("utf8");
  child.stdout.on("data", (chunk) => {
    eventBytes += Buffer.byteLength(chunk);
    if (eventBytes > EVENTS_LIMIT_BYTES) return stop("output_limit");
    if (!events.write(chunk)) {
      child.stdout.pause();
      events.once("drain", () => child.stdout.resume());
    }
    pending += chunk;
    let index;
    while ((index = pending.indexOf("\n")) >= 0) {
      const line = pending.slice(0, index);
      pending = pending.slice(index + 1);
      if (dropping) dropping = false;
      else readLine(line);
    }
    if (pending.length > LINE_LIMIT_CHARACTERS) {
      if (!dropping) job.dropped_lines = (job.dropped_lines || 0) + 1;
      dropping = true;
      pending = "";
    }
  });
  let stderrBytes = 0;
  let stderrHead = Buffer.alloc(0);   // The start of the error output, where an agent that cannot start says why.
  child.stderr.on("data", (chunk) => {
    if (stderrBytes < STDERR_LIMIT_BYTES) errors.write(chunk.subarray(0, STDERR_LIMIT_BYTES - stderrBytes));
    stderrBytes += chunk.length;
    if (stderrHead.length < STDERR_HEAD_BYTES) stderrHead = Buffer.concat([stderrHead, chunk]).subarray(0, STDERR_HEAD_BYTES);
  });
  child.stdin.on("error", () => {});   // An agent that exits early closes its stdin; the exit says why.
  child.stdin.end(task);

  // "close" comes after the output streams have ended, so no event is lost. A process the agent left behind can keep
  // them open: on Linux its group is ended at exit, and on Windows the streams are closed two seconds after the exit.
  const exitCode = await new Promise((resolve) => {
    child.on("error", (error) => {
      reader.error = "The agent could not start: " + error.message;
      resolve(null);
    });
    child.on("exit", (code) => {
      endGroup(child.pid);
      setTimeout(() => {
        child.stdout.destroy();
        child.stderr.destroy();
        resolve(code);
      }, 2000);
    });
    child.on("close", (code) => resolve(code));
  });
  signal.removeEventListener("abort", onAbort);
  if (!dropping) readLine(pending);   // A last line without its newline.
  if (stderrBytes > STDERR_LIMIT_BYTES) errors.write(`\n[AI Meter: ${stderrBytes - STDERR_LIMIT_BYTES} more bytes not kept]\n`);
  await Promise.all([new Promise((resolve) => events.end(resolve)), new Promise((resolve) => errors.end(resolve))]);

  // The final key check comes first, before anything the agent produced is attached to the job: the key file again
  // (a key added or rotated meanwhile is redacted too), then its revision. If either cannot be read, or the keys changed
  // more than once, only withheld content is ever attached, and Git is not asked to describe the agent's changes; the
  // guard then holds the reason for every later save, the worker's error path included.
  try {
    const later = managedSecrets(plan);
    guard.withheld = uncoveredKeyChange(guard.revision, keysRevision(plan));
    guard.secrets = union(guard.secrets, later);
  } catch (error) {
    guard.withheld = error.message;
  }
  const summary = withoutSecrets(summarise(reader, exitCode, stopped));
  explainExit(summary, reader, exitCode, stopped, withoutSecrets(stderrHead.toString("utf8")));
  if (summary.answer.length > ANSWER_LIMIT) {
    summary.answer = summary.answer.slice(0, ANSWER_LIMIT);
    summary.answer_truncated = true;
  }
  job.exit_code = exitCode;
  const agentEndedAt = Date.now();
  if (guard.withheld) {
    job.summary = withheldSummary(summary);
    if (job.worktree) job.worktree = { ...job.worktree, withheld: true };
    job.warnings = [...new Set([...(job.warnings || []), "managed_key_check_failed"])];
  } else {
    job.summary = summary;
    // Some models answer without opening a file, or say that they cannot (gpt-6-luna in Codex's read-only sandbox,
    // 2026-12-29), and the agent still ends normally.
    if (summary.outcome === "completed" && !summary.activity) job.warnings = [...new Set([...(job.warnings || []), "agent_used_no_tools"])];
    if (job.worktree) job.worktree = describeChanges(job.worktree);
  }
  try {
    await release(job.lease_id, {
      outcome: summary.outcome,
      requests: summary.requests,
      rate_limited: summary.rate_limited,
      ...(summary.cost > 0 ? { cost: summary.cost } : {}),
      ...(summary.input_tokens === null ? {} : { input_tokens: summary.input_tokens, output_tokens: summary.output_tokens }),
    });
    job.released = true;
  } catch (error) {
    job.release_error = error.message;
  }
  // Claude Code reports the room its plan has left in its own events; otherwise AI Meter reads the service again.
  if (summary.plan_after) job.plan_after = summary.plan_after;
  else await readRoomAfter(job, summary.outcome, agentEndedAt);
  job.status = summary.outcome;
  if (summary.outcome !== "completed") job.error = summary.error;
  if (guard.withheld) job.error = withheldError(guard.withheld);
  job.ended_at = new Date().toISOString();
  save(job, guard);

  // The snapshot goes once the end is saved, so the coordinator never waits on it. On Windows a WSL agent's folder
  // stays open for some time after the agent exits (seen for over ten seconds on 2026-11-11), so the worker keeps
  // trying for a minute; what is still left then is removed when the next job starts (prune).
  if (job.snapshot && !(await removeSnapshotPatiently(job.snapshot))) {
    job.snapshot.left_behind = true;
    save(job, guard);
  }
}

const WITHHELD = "The agent's answer, activity and changes are withheld: the managed Pi's keys could not be checked after it ended, so they could not be removed";

/** job.error for a job whose output is withheld, with the reason (never quoting the key file). */
const withheldError = (reason) => WITHHELD + " (" + reason + ")";

/**
 * A summary without anything the agent produced that could quote a key the plugin does not know: the answer, the
 * activity and the agent's error are replaced or left out. Counters stay, so that the lease is released with them.
 */
function withheldSummary(summary) {
  const { activity, answer_truncated, recovered_errors, ...rest } = summary;
  return { ...rest, answer: WITHHELD + ".", error: rest.error === null ? null : WITHHELD + "." };
}

/**
 * A failure that the agent's events do not explain (it reported no error of its own and was not stopped by the plugin)
 * gets the exit code and the start of the agent's error output, where it says why: Pi without a key exits with 1
 * before agent_settled and writes "No API key found for openrouter." there, after a warning when the model is not in
 * its list and before pointers to its documentation (seen with Pi 1.5.2 on Windows, 2026-11-20), so neither the
 * first nor the last line alone would do. Only the agent's own output is quoted, as one line cut to 300 characters;
 * nothing from the environment is added.
 */
function explainExit(summary, reader, exitCode, stopped, errorOutput) {
  if (summary.outcome !== "failed" || stopped || reader.error) return;
  const line = errorOutput.split(/\r?\n/).map((l) => l.trim()).filter(Boolean).join(" ");
  if (!line) return;
  const said = (Number.isInteger(exitCode) ? "The agent exited with code " + exitCode + "; its" : "The agent's") + " error output starts: " + shortError(line);
  summary.error = summary.error ? summary.error + " " + said : said;
}

async function removeSnapshotPatiently(snapshot) {
  for (let attempt = 0; attempt < 30; attempt++) {
    if (removeSnapshot(snapshot)) return true;
    await sleep(2000);
  }
  return false;
}

/**
 * Record the room the task left (job.plan_after or job.room.after), from a fresh reading by AI Meter (get_limits), when
 * the room before it is known. It includes anything else the account used meanwhile, on any app or PC. AI Meter does
 * not read a service more often than its minimum interval, so the reading can be older than the task's end and miss its
 * use: read_at says how new it is, and job.room_read_early that it is older. Not for a cancelled task, whose coordinator
 * is waiting for the cancellation. A reading that fails leaves the room after unknown, never the job failed.
 */
async function readRoomAfter(job, outcome, agentEndedAt) {
  const onPlan = job.candidate.billing === "included_in_plan";
  if (outcome === "cancelled" || !(onPlan ? job.plan?.windows : job.room?.before)) return;
  let entry;
  try {
    const { service } = job.candidate;
    const found = await withMeter((meter) => meter.call("get_limits", { service, refresh: true }));
    entry = (found.services || []).find((s) => s.service === service || s.id === service);
  } catch {
    return;
  }
  if (!entry) return;
  const readAt = entry.read_at ? { read_at: entry.read_at } : {};
  if (onPlan) {
    const windows = windowsAfter(job.plan.windows, entry.limits || []);
    if (!windows.length) return;
    job.plan_after = windows.map((w) => ({ ...w, source: "ai_meter", ...readAt }));
  } else {
    const after = roomOf((entry.free_pools || []).find((p) => p.pool === job.room.pool));
    if (!after) return;
    job.room.after = { ...after, ...readAt };
  }
  // Times are given to the second.
  if (entry.read_at && Date.parse(entry.read_at) < Math.floor(agentEndedAt / 1000) * 1000) job.room_read_early = true;
}

/**
 * The windows a plan task drew on, as limits states them now: each by its length and the models it covers, since a plan
 * can have a window per model group (Antigravity) or model (Claude's Opus) and another group's says nothing about this
 * task. used_percent is the window's own; remaining_percent can be capped by a tighter one. An AI Meter from before
 * window and models existed names its main windows in kind.
 */
function windowsAfter(before, limits) {
  const lengthOf = (limit) => limit.window ?? (limit.kind === "5h" || limit.kind === "7d" ? limit.kind : null);
  return before.flatMap((w) => {
    const now = limits.find((l) => lengthOf(l) === w.window && (l.models ?? null) === (w.models ?? null) && typeof l.used_percent === "number");
    if (!now) return [];
    return [{ ...pick(w, ["window", "models"]), remaining_percent: Math.round((100 - now.used_percent) * 10) / 10, ...pick(now, ["resets_at"]) }];
  });
}

/** What a pool has left, from its headroom: the share and count of its tightest limit, and a free tier's budget. Null when no count is known. */
function roomOf(headroom) {
  if (typeof headroom?.remaining_share !== "number") return null;
  const { budget } = headroom;
  return {
    ...pick(headroom, ["remaining_share", "binding_limit", "remaining", "limit"]),
    ...(budget ? pick(budget, ["spendable", "unit"]) : {}),
  };
}

function release(leaseId, outcome) {
  return withMeter((meter) => meter.call("release_capacity", { lease_id: leaseId, ...outcome }));
}

/**
 * Stop an agent and the processes it started. On Windows, taskkill /T /F, which also ends an agent started in WSL
 * through wsl.exe. Elsewhere SIGINT to its process group, then SIGKILL to what is left five seconds later; force
 * (an agent whose worker died) sends SIGKILL at once. An agent from before process groups is signalled alone.
 */
function stopProcess(pid, child, force = false) {
  if (!pid || !alive(pid)) return;
  if (process.platform === "win32") {
    try {
      execFileSync("taskkill", ["/PID", String(pid), "/T", "/F"], { stdio: "ignore", windowsHide: true });
    } catch {
      // Already gone.
    }
    return;
  }
  signalGroup(pid, force ? "SIGKILL" : "SIGINT");
  if (!force) setTimeout(() => signalGroup(pid, "SIGKILL"), 5000).unref();
}

/**
 * After the agent exited, end anything it left in its process group (Linux; see stopProcess for Windows). Only the
 * group: the agent's own pid is free once it exited, and may already be another process's.
 */
function endGroup(pid) {
  if (!OWN_PROCESS_GROUP || !pid) return;
  try {
    process.kill(-pid, "SIGKILL");
  } catch {
    // Nothing left.
  }
}

function signalGroup(pid, signalName) {
  try {
    process.kill(-pid, signalName);
  } catch {
    try {
      process.kill(pid, signalName);
    } catch {
      // Already gone.
    }
  }
}

/**
 * Remove the snapshots that ended jobs left behind, and the folders of jobs that ended more than a week ago, or whose
 * worker died that long ago.
 */
function prune() {
  if (!existsSync(root())) return;
  const limit = Date.now() - KEEP_DAYS * 86400000;
  for (const name of readdirSync(root())) {
    const file = join(folderOf(name), "job.json");
    try {
      if (!ENDED.has(view(JSON.parse(readFileSync(file, "utf8"))).status)) continue;
      // A snapshot is a copy of the user's files: it goes as soon as its job has ended, whatever its age.
      rmSync(join(snapshots(), name), { recursive: true, force: true });
      if (statSync(file).mtimeMs < limit) rmSync(folderOf(name), { recursive: true, force: true });
    } catch {
      // Not a job folder, or one being written.
    }
  }
  // Idempotency keys last as long as the jobs they name.
  if (!existsSync(requests())) return;
  for (const name of readdirSync(requests())) {
    try {
      if (statSync(join(requests(), name)).mtimeMs < limit) rmSync(join(requests(), name), { force: true });
    } catch {
      // Removed meanwhile.
    }
  }
}

/** Why no candidate was tried although some match: none of them takes the effort asked for. */
function noEffort(effort, matching) {
  const offered = EFFORTS.filter((level) => matching.some((c) => c.efforts?.includes(level)));
  return offered.length
    ? `No candidate that matches this task takes effort ${effort}; those that do take a choice offer ${offered.join(", ")}. See efforts in delegate_candidates.`
    : `No candidate that matches this task takes a choice of effort. Leave effort out to use the agent's own default.`;
}

function pick(source, keys) {
  const out = {};
  for (const key of keys) if (source?.[key] !== undefined && source[key] !== null && source[key] !== "") out[key] = source[key];
  return out;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A short synchronous pause, for start(), which stays synchronous: only while another call is writing a key. */
const sleepSync = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
