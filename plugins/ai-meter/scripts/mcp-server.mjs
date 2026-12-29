#!/usr/bin/env node
// The plugin's MCP server, used by both coordinators: Claude Code starts it from .mcp.json, Codex from mcp.json.
// It speaks newline-delimited JSON-RPC on stdio, with no dependencies. A delegated task runs as a background job
// (lib/jobs.mjs). The coordinator follows next until it receives the report.
//
// The server may run in the plugin's folder (Codex) or the project's (Claude Code), so every tool that works on files
// takes the folder explicitly.
//
// The coordinator is never asked to poll (the design follows T3 Code's delegate_task, docs/plans/t3-style-delegation.md):
// a report of a job still running carries next, what to do instead, and wait_command, a command that ends when the job
// does and prints its report, for coordinators that wake when a background command ends. Each Codex thread or other server process
// has its own session: the jobs it started carry its session id, and every answer lists those that ended and whose
// report the coordinator has not read yet (ended_jobs). A report of an ended job counts as read.

import { randomUUID } from "node:crypto";
import * as claude from "./lib/claude.mjs";
import * as jobs from "./lib/jobs.mjs";
import { place, withMeter } from "./lib/meter.mjs";
import { coordinatorService } from "./lib/plan.mjs";
import * as report from "./lib/report.mjs";
import { VERSION } from "./lib/version.mjs";

const MAXIMUM_WAIT_SECONDS = 50;   // Fits even a client with a 60 s tool timeout.
const ANTIGRAVITY_RESULT_LIMIT = 8000;   // Antigravity CLI caps inline MCP results near 10 KB.
const REQUEST_LIMIT_CHARACTERS = 1024 * 1024;   // A task is text; a longer line is refused, and the server goes on.
let client = "unknown";
const serverSession = randomUUID();

const text = (description) => ({ type: "string", description });
const integer = (description) => ({ type: "integer", description });
const choice = (description, ...values) => ({ type: "string", enum: values, description });
const waitSeconds = integer(`Seconds to wait for the job to end before answering, at most ${MAXIMUM_WAIT_SECONDS} (default 0).`);
const needs = {
  service: text("Only this service, such as openrouter."),
  min_context: integer("Smallest context window the task needs, in tokens."),
  cost_policy: choice("free_only (default): only models whose list states a zero price. free_or_unconfirmed: also models whose price the service does not state.", "free_only", "free_or_unconfirmed"),
};
const freeTier = (verb) => ({
  type: "boolean",
  description: verb + " free-tier models (Cloudflare Workers AI): priced, but free within a daily allocation. The plugin stops the agent when its requests reach the budget AI Meter grants; one request can still cross it, and on a paid plan that request is billed. Only with the user's agreement. Default false.",
});
const PLANS = "Codex on the ChatGPT plan (openai), Claude Code on the Claude plan (claude), Antigravity CLI on the Google account's quotas (antigravity), each with its own sign-in and never pay-as-you-go, only for plans the user allowed in AI Meter's Settings and never the plan this coordinator runs on. ";
const includePlan = {
  type: "boolean",
  description: "Also list the user's subscription plans: " + PLANS + "They come after local and free models, one whose room is about to be lost at a reset first. Default false.",
};
const allowPlan = text("The service of the one subscription plan the user agreed to for this task: " + PLANS + "Local and free models are still tried first, and no other plan is used when this one cannot take the task: ask the user again. \"true\" is enough only when a single plan is in play. Default: no plan.");
const coordinator = text("The service this coordinator runs on (claude, openai or antigravity), when it is not Claude Code, Codex or Antigravity CLI on its own plan: its plan is never used. Known from the client by default.");
const bestEffort = (verb) => ({
  type: "boolean",
  description: verb + " best-effort candidates: models whose service states no price or capabilities, filled in from an agent's own model list. They may fail, stop or meet unstated limits. Only with the user's agreement. Default false.",
});

/**
 * What a client may run without asking the user first: Codex asks before any tool that does not say it is read-only.
 * delegate still asks, since the task and the files the agent reads go to the model's provider.
 */
const READS = { readOnlyHint: true, openWorldHint: false };

const TOOLS = [
  {
    name: "delegate",
    annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: true },
    description:
      "Hand a self-contained task to a coding agent on a local or free model (or, with allow_plan, on one of the user's subscription plans), chosen with AI Meter: the first candidate in AI Meter's order " +
      "whose agent can be started here and whose pool has room. Returns a job id at once. Follow next while the job runs. " +
      "The workspace must be in a Git repository. read_only (default) gives the agent reading tools only, on a copy of the " +
      "files Git tracks or would track, without .env and other files whose names suggest secrets. modify runs it in a new " +
      "Git worktree on its own branch, made from the last commit; nothing is merged. The task and every file the agent " +
      "reads go to the model's provider. Give the whole context the task needs and check the answer.",
    inputSchema: {
      type: "object",
      properties: {
        task: text("The full instructions for the agent. It sees only this and the workspace."),
        workspace: text("Absolute path of the folder the task works in, inside a Git repository: usually its root."),
        mode: choice("read_only (default) or modify.", "read_only", "modify"),
        ...needs,
        model: text("Only this model id."),
        effort: choice("How long the model reasons. Only candidates that list it in efforts are used (see delegate_candidates). Default: the agent's own.", ...jobs.EFFORTS),
        runtime: text("Only this agent, such as pi or opencode."),
        where: choice("Only agents in this place.", "windows", "wsl"),
        distro: text("Only agents in this WSL distribution."),
        managed: { type: "boolean", description: "true: only AI Meter's managed Pi, a copy the user installed in AI Meter's Settings, inside WSL or on Windows (pin one with where; the Windows copy takes Windows folders only); false: only agents the user installed. Default: either." },
        allow_best_effort: bestEffort("Also use, after every ordinary candidate,"),
        allow_free_tier: freeTier("Also use"),
        allow_plan: allowPlan,
        coordinator,
        timeout_seconds: integer(`Stop the agent after this long: default ${jobs.DEFAULT_TIMEOUT_SECONDS}, at most ${jobs.MAXIMUM_TIMEOUT_SECONDS}.`),
        wait_seconds: integer(`Seconds to wait for the job to end before answering, at most ${MAXIMUM_WAIT_SECONDS} (default 0). Only when this turn needs the result.`),
        client_request_id: text("Idempotency key, at most 256 characters. Reuse it to retry the same call: it returns the job already started. A new task needs a new key."),
      },
      required: ["task", "workspace"],
    },
  },
  {
    name: "delegate_result",
    annotations: READS,
    description: "A delegated job's report: status and duration, what the task drew on (candidate.billing) with the room before and after it (plan for a subscription plan, room for a free pool), the agent's answer, what the agent did (activity: its tool calls, files written, commands and their results, to check the answer against), requests and tokens, the change made by a modify task, and why candidates were skipped. On a running job, follow next instead of calling it again.",
    inputSchema: { type: "object", properties: { job_id: text("The job from delegate."), wait_seconds: waitSeconds }, required: ["job_id"] },
  },
  {
    name: "delegate_wait",
    annotations: READS,
    description: `Wait up to ${MAXIMUM_WAIT_SECONDS} s for any of these jobs to end. Ended ones come with their full report. Only when you have no other work and cannot run wait_command in the background.`,
    inputSchema: {
      type: "object",
      properties: { job_ids: { type: "array", items: { type: "string" }, minItems: 1, maxItems: jobs.MAXIMUM_ACTIVE_JOBS, description: "The jobs to wait for." }, wait_seconds: integer(`At most ${MAXIMUM_WAIT_SECONDS} (default ${MAXIMUM_WAIT_SECONDS}).`) },
      required: ["job_ids"],
    },
  },
  {
    name: "delegate_status",
    annotations: READS,
    description: "The latest delegated jobs of this session, newest first, with status and candidate, and how many other sessions' jobs are kept on this PC.",
    inputSchema: {
      type: "object",
      properties: {
        limit: integer("How many jobs, default 10."),
        all: { type: "boolean", description: "Also other sessions' jobs, which can belong to other projects. Only when the user asks for them, for example to find a task started before this session was restarted. Default false." },
      },
    },
  },
  {
    name: "delegate_cancel",
    annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: false },
    description: "Stop a delegated job's agent and release its capacity lease.",
    inputSchema: { type: "object", properties: { job_id: text("The job to stop.") }, required: ["job_id"] },
  },
  {
    name: "delegate_candidates",
    annotations: READS,
    description: "Where a task could run now, from AI Meter: candidates in order (local, free, then plans when asked for), each with its context, reply size, efforts and why it stands there; each pool's room; plans, the room and reset of every subscription plan and whether a task could use it, always; why other models are left out and which agents were found. Starts nothing.",
    inputSchema: { type: "object", properties: { ...needs, include_best_effort: bestEffort("Also list"), include_free_tier: freeTier("Also list"), include_plan: includePlan, coordinator } },
  },
];

/** How long a wait may last: the seconds asked for, within 0 and the most an MCP call can hold. */
const seconds = (value, fallback = 0) => Math.min(Math.max(value === undefined || value === null ? fallback : Number(value) || 0, 0), MAXIMUM_WAIT_SECONDS);

const isAntigravity = (name) => {
  const lower = String(name || "").toLowerCase();
  return lower.includes("antigravity") || lower.includes("agy");
};

/**
 * What a coordinator should do while a job runs, by client. Claude Code wakes when a background command ends; so does
 * Antigravity CLI (clientInfo "antigravity-client"). Other clients have no wake this server can use, so they wait in
 * bounded calls once they have nothing else to do.
 */
function nextFor(job, running = [job]) {
  const name = client.toLowerCase();
  if (name.includes("codex")) {
    const ids = JSON.stringify(running.map((item) => item.id));
    return `Continue other work, then before ending this turn call delegate_wait with job_ids ${ids} plus any other pending ids (default 50 s). Follow next on timeout. In Code Mode use yield_time_ms 60000 and resume a yielded cell with wait. Do not poll, sleep or background wait_command. Codex will not wake an idle turn.`;
  }
  if (name.startsWith("claude")) return claude.next(job);
  if (isAntigravity(name)) {
    return "Run wait_command as a background command (run_command with WaitMsBeforeAsync: 500). It ends when the job does and prints its report, which wakes you. Then continue other work or end your turn. Do not call delegate_result or delegate_wait in a loop, do not poll manage_task, and do not sleep.";
  }
  return `When no other work is left, call delegate_wait with job_ids ["${job.id}"]; it returns as soon as the job ends. Do not sleep or call delegate_result in a loop.`;
}

/** A job's report as this server returns it: a running one says what to do next. */
function reportOf(job) {
  const result = report.full(job, jobs.root());
  if (jobs.hasEnded(job)) return result;
  return { ...result, next: nextFor(job), wait_command: claude.waitCommand([job.id]) };
}

async function call(name, rawArgs, session) {
  // Antigravity CLI adds a display-only toolSummary argument to MCP calls: it is dropped before the arguments are read.
  const { toolSummary: _toolSummary, ...args } = rawArgs || {};
  const wait = seconds(args.wait_seconds);
  switch (name) {
    case "delegate": {
      const job = jobs.start({ ...args, client, session });
      return { ...reportOf(await jobs.wait(job.id, wait)), ...(job.reused ? { reused: true } : {}) };
    }
    case "delegate_result":
      return reportOf(await jobs.wait(args.job_id, wait));
    case "delegate_wait": {
      const ids = Array.isArray(args.job_ids) ? args.job_ids : [];
      if (!ids.length || ids.length > jobs.MAXIMUM_ACTIVE_JOBS) throw new Error(`job_ids needs 1 to ${jobs.MAXIMUM_ACTIVE_JOBS} job ids.`);
      const found = await jobs.waitAny(ids, seconds(args.wait_seconds, MAXIMUM_WAIT_SECONDS));
      const running = found.filter((job) => !jobs.hasEnded(job));
      return {
        ended: found.filter(jobs.hasEnded).map(reportOf),
        running: running.map(report.brief),
        ...(running.length ? { next: nextFor(running[0], running) } : {}),
      };
    }
    case "delegate_status": {
      // Another session's task can hold another project's content, so it is shown only when asked for.
      const every = jobs.list(Infinity);
      const shown = args.all === true ? every : every.filter((job) => job.session === session);
      const others = every.length - shown.length;
      return {
        jobs: shown.slice(0, Math.max(Number(args.limit) || 10, 1)).map(report.brief),
        ...(others ? { other_sessions_jobs: others, other_sessions_note: "Jobs of other sessions, perhaps of other projects, are left out. Pass all: true only if the user asks for them." } : {}),
      };
    }
    case "delegate_cancel":
      return reportOf(await jobs.cancel(args.job_id));
    case "delegate_candidates": {
      const from = place();
      const { coordinator: named, ...asked } = args;
      const own = coordinatorService(named, client);
      return report.candidates(await withMeter((meter) => meter.call("list_candidates", { tools: true, ...(from ? { from } : {}), ...asked, ...(own ? { coordinator: own } : {}) })));
    }
    default:
      throw new Error("Unknown tool: " + name);
  }
}

/**
 * Every answer lists this session's jobs that ended and whose report the coordinator has not read, apart from those
 * the answer itself reports, so that an end is seen at the next call of any tool even without a wake.
 */
function withEndedJobs(result, session) {
  const shown = new Set([result.job_id, ...(result.ended || []), ...(result.jobs || [])].map((r) => r?.job_id ?? r).filter(Boolean));
  const ended = jobs.undelivered(session).filter((job) => !shown.has(job.id));
  if (!ended.length) return result;
  return { ...result, ended_jobs: ended.map(report.brief), ended_jobs_note: "These delegated jobs ended. Read each report with delegate_result." };
}

/** The answer's ended jobs whose report it carries: they count as read once it has been written (answer). */
const DELIVERS = Symbol("delivers");

/**
 * The ended jobs whose report an answer carries whole. A report shortened to fit the client stays unread, so that it is
 * listed again, unless it is delegate_result's own answer: that is the fullest report the client can take.
 */
function delivered(tool, result) {
  if (!["delegate", "delegate_result", "delegate_wait", "delegate_cancel"].includes(tool)) return [];
  const whole = (r) => r && typeof r.job_id === "string" && jobs.hasEnded(r) && (tool === "delegate_result" || !r.result_truncated);
  return [result, ...(Array.isArray(result.ended) ? result.ended : [])].filter(whole).map((r) => r.job_id);
}

async function handle(message) {
  const { id, method, params } = message;
  switch (method) {
    case "initialize":
      client = params?.clientInfo?.name || client;
      return {
        protocolVersion: params?.protocolVersion || "2025-06-18",
        capabilities: { tools: {} },
        serverInfo: { name: "ai-meter-delegate", version: VERSION },
      };
    case "ping":
      return {};
    case "tools/list":
      return { tools: TOOLS };
    case "tools/call":
      try {
        // Codex can share one server across threads. The root thread id is also the Stop hook's session_id.
        const thread = params._meta?.threadId;
        const session = client.toLowerCase().includes("codex") && typeof thread === "string" && thread
          ? "codex:" + thread : serverSession;
        const raw = withEndedJobs(await call(params.name, params.arguments || {}, session), session);
        const agy = isAntigravity(client);
        const result = agy ? report.fitLimit(raw, ANTIGRAVITY_RESULT_LIMIT) : raw;
        const text = agy ? JSON.stringify(result) : JSON.stringify(result, null, 2);
        return { content: [{ type: "text", text }], structuredContent: result, [DELIVERS]: delivered(params.name, result) };
      } catch (error) {
        return { content: [{ type: "text", text: error.message }], isError: true };
      }
    default:
      if (id === undefined) return undefined;   // A notification needs no answer.
      throw Object.assign(new Error("Method not found: " + method), { code: -32601 });
  }
}

const send = (message, written) => process.stdout.write(JSON.stringify({ jsonrpc: "2.0", ...message }) + "\n", (error) => !error && written && written());

/** Why a parsed line is not a request or notification this server can handle, or null when it is one. */
function invalid(message) {
  if (message === null || typeof message !== "object" || Array.isArray(message)) return "A request must be a JSON object.";
  if (typeof message.method !== "string") return "A request needs a method.";
  if (message.id !== undefined && typeof message.id !== "string" && typeof message.id !== "number") return "A request id must be a string or a number.";
  if (message.params !== undefined && (message.params === null || typeof message.params !== "object")) return "params must be an object.";
  if (message.method === "tools/call" && typeof message.params?.name !== "string") return "tools/call needs params.name.";
  return null;
}

async function answer(line) {
  if (line.length > REQUEST_LIMIT_CHARACTERS) return send({ id: null, error: { code: -32600, message: "Request longer than " + REQUEST_LIMIT_CHARACTERS + " characters." } });
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    return send({ id: null, error: { code: -32700, message: "Parse error" } });
  }
  const reason = invalid(message);
  if (reason) return send({ id: typeof message?.id === "string" || typeof message?.id === "number" ? message.id : null, error: { code: -32600, message: reason } });
  try {
    const result = await handle(message);
    // A report counts as read only once written to the client (the symbol key is left out of the JSON).
    if (message.id !== undefined && result !== undefined) send({ id: message.id, result }, () => (result[DELIVERS] || []).forEach(jobs.markDelivered));
  } catch (error) {
    if (message.id !== undefined) send({ id: message.id, error: { code: error.code || -32603, message: error.message } });
  }
}

// Lines are split by hand rather than with readline, so that an endless line is dropped as it arrives instead of
// being held in memory: its start is answered with an error, and the rest is skipped up to the next newline.
let buffer = "";
let skipping = false;
process.stdin.setEncoding("utf8");
process.stdin.on("data", (chunk) => {
  buffer += chunk;
  let index;
  while ((index = buffer.indexOf("\n")) >= 0) {
    const line = buffer.slice(0, index);
    buffer = buffer.slice(index + 1);
    if (skipping) skipping = false;
    else if (line.trim()) answer(line.trim());
  }
  if (buffer.length > REQUEST_LIMIT_CHARACTERS) {
    if (!skipping) send({ id: null, error: { code: -32600, message: "Request longer than " + REQUEST_LIMIT_CHARACTERS + " characters." } });
    skipping = true;
    buffer = "";
  }
});
process.stdin.on("end", () => buffer.trim() && !skipping && answer(buffer.trim()));
