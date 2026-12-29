#!/usr/bin/env node
// The plugin's Claude Code hooks (hooks/claude-hooks.json), so that a delegated job's end is never missed:
//
//   node claude-hook.mjs session-start   adds a few lines on following delegated jobs without polling
//   node claude-hook.mjs stop            keeps Claude from ending its turn while a job of this session has an unread
//                                        report, or still runs with no background wait to wake Claude when it ends
//
// Each reads the hook's input (JSON) on stdin and prints the hook's answer (JSON) on stdout, or nothing to let the
// event through. Any failure lets it through too: a broken hook must not hold a session.
//
// Which jobs are this session's. The MCP server's own session id lives in its process, and Claude Code gives a
// stdio server nothing documented that names Claude's session. The Stop hook gets the session's transcript instead:
// the jobs it started are those whose ids appear in the results of its delegate calls there. That needs no state
// shared with the server, and holds across /clear and resume, since it reads what Claude itself recorded.
//
// No loops. Claude passes stop_hook_active once a Stop hook has already sent it back to work. The hook then lets the
// stop through when what it would report is what it reported last time (kept per session, beside the jobs folder):
// Claude saw it and chose to stop. A job that ended since is new, and is reported once more.

import { createHash } from "node:crypto";
import { closeSync, existsSync, fstatSync, mkdirSync, openSync, readdirSync, readFileSync, readSync, rmSync, statSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import * as claude from "./lib/claude.mjs";
import * as jobs from "./lib/jobs.mjs";

const TRANSCRIPT_LIMIT_BYTES = 64 * 1024 * 1024;   // Only the end of a longer transcript is read.
const KEEP_DAYS = 7;

const INSTRUCTIONS =
  "AI Meter delegation: follow a running job's `next`. Run its `wait_command` with Bash, run_in_background: true and the timeout `next` gives; it ends with the job and wakes you. " +
  "Never poll it (delegate_result or delegate_wait in a loop, sleep, Monitor, ScheduleWakeup). Read every job listed in `ended_jobs`.";

/** The last bytes of a file, at most limit, as text. */
function tail(file, limit) {
  const descriptor = openSync(file, "r");
  try {
    const size = fstatSync(descriptor).size;
    const length = Math.min(size, limit);
    const buffer = Buffer.alloc(length);
    readSync(descriptor, buffer, 0, length, size - length);
    return buffer.toString("utf8");
  } finally {
    closeSync(descriptor);
  }
}

/** The ids of the jobs this session's delegate calls started, read from its transcript, in order of appearance. */
function delegatedJobs(transcriptPath) {
  if (!transcriptPath || !existsSync(transcriptPath)) return [];
  const calls = new Set();
  const ids = new Set();
  for (const line of tail(transcriptPath, TRANSCRIPT_LIMIT_BYTES).split("\n")) {
    if (!line.includes("tool_use")) continue;
    let entry;
    try {
      entry = JSON.parse(line);
    } catch {
      continue;   // The first line of a cut transcript, or one being written.
    }
    const content = Array.isArray(entry?.message?.content) ? entry.message.content : [];
    for (const item of content) {
      // The tool is mcp__plugin_ai-meter_ai-meter-delegate__delegate as a plugin, mcp__ai-meter-delegate__delegate when added by hand.
      if (item?.type === "tool_use" && /ai-meter-delegate__delegate$/.test(item.name || "")) calls.add(item.id);
      if (item?.type === "tool_result" && calls.has(item.tool_use_id)) {
        for (const match of JSON.stringify(item.content ?? "").matchAll(/job_id\\*"\s*:\s*\\*"([a-z0-9-]+)\\*"/g)) ids.add(match[1]);
      }
    }
  }
  return [...ids];
}

/** This session's jobs that ended with an unread report, and those still running with no background wait on them. */
function pendingJobs(input) {
  const waits = (input.background_tasks || []).map((task) => task.command || "").filter((command) => command.includes("delegate.mjs"));
  const unread = [];
  const unwatched = [];
  for (const id of delegatedJobs(input.transcript_path)) {
    let job;
    try {
      job = jobs.view(jobs.load(id));
    } catch {
      continue;   // Removed a week after it ended.
    }
    if (jobs.hasEnded(job)) {
      if (!jobs.isDelivered(id)) unread.push(job);
    } else if (!waits.some((command) => command.includes(id))) {
      unwatched.push(job);
    }
  }
  return { unread, unwatched };
}

const stateFolder = () => join(dirname(jobs.root()), "claude-stop-hook");
const stateFile = (session) => join(stateFolder(), createHash("sha256").update(String(session)).digest("hex").slice(0, 32) + ".json");

/** Remember what the hook reported for a session, and forget sessions untouched for a week. */
function remember(session, state) {
  mkdirSync(stateFolder(), { recursive: true });
  const old = Date.now() - KEEP_DAYS * 86400 * 1000;
  for (const name of readdirSync(stateFolder())) {
    const file = join(stateFolder(), name);
    if (statSync(file).mtimeMs < old) rmSync(file, { force: true });
  }
  writeFileSync(stateFile(session), state);
}

const reported = (session) => (existsSync(stateFile(session)) ? readFileSync(stateFile(session), "utf8") : null);

/** The Stop hook's answer: a block with what to do, or undefined to let the stop through. */
function stop(input) {
  const { unread, unwatched } = pendingJobs(input);
  if (!unread.length && !unwatched.length) return undefined;
  const state = JSON.stringify({ unread: unread.map((job) => job.id), unwatched: unwatched.map((job) => job.id) });
  if (input.stop_hook_active && reported(input.session_id) === state) return undefined;
  remember(input.session_id, state);

  const reasons = [];
  if (unread.length) {
    const ids = unread.map((job) => job.id);
    reasons.push(`Delegated jobs ended and their reports are unread: ${ids.join(", ")}. Read them now with Bash: ${claude.waitCommand(ids)} (it returns at once), or with delegate_result for each. Check each answer before using it.`);
  }
  if (unwatched.length) {
    const ids = unwatched.map((job) => job.id);
    reasons.push(`Delegated jobs still run with nothing to wake you when they end: ${ids.join(", ")}. Run ${claude.waitCommand(ids)} with Bash, run_in_background: true and timeout: ${claude.backgroundTimeout(unwatched)}, then end your turn.`);
  }
  return { decision: "block", reason: reasons.join(" ") };
}

/** The SessionStart hook's answer. */
const sessionStart = () => ({ hookSpecificOutput: { hookEventName: "SessionStart", additionalContext: INSTRUCTIONS } });

async function main() {
  let data = "";
  process.stdin.setEncoding("utf8");
  for await (const chunk of process.stdin) data += chunk;
  const input = data.trim() ? JSON.parse(data) : {};
  const event = process.argv[2];
  const answer = event === "session-start" ? sessionStart() : event === "stop" ? stop(input) : undefined;
  if (answer) process.stdout.write(JSON.stringify(answer) + "\n");
}

main().catch((error) => process.stderr.write("ai-meter hook: " + error.message + "\n"));
