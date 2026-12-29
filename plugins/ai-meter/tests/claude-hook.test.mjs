// The plugin's Claude Code hooks (scripts/claude-hook.mjs), run as Claude Code runs them: the hook's input on stdin,
// its answer on stdout. Jobs and transcripts are made up here; no agent runs.

import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { backgroundTimeout } from "../scripts/lib/claude.mjs";

const hook = join(dirname(fileURLToPath(import.meta.url)), "..", "scripts", "claude-hook.mjs");
const DELEGATE = "mcp__plugin_ai-meter_ai-meter-delegate__delegate";

/** A jobs folder and a transcript of its own for each test. */
function setUp() {
  const folder = mkdtempSync(join(tmpdir(), "ai-meter-hook-"));
  const transcript = join(folder, "session.jsonl");
  writeFileSync(transcript, "");
  return { folder, transcript, env: { ...process.env, AI_METER_JOBS: join(folder, "jobs") } };
}

/** A job as the worker leaves it on disk; a running one belongs to this live process, so it is not taken as orphaned. */
function job(folder, id, status, fields = {}) {
  mkdirSync(join(folder, "jobs", id), { recursive: true });
  const running = status === "running" ? { worker_pid: process.pid } : { ended_at: new Date().toISOString() };
  writeFileSync(join(folder, "jobs", id, "job.json"), JSON.stringify({ id, status, created_at: new Date().toISOString(), timeout_seconds: 1200, ...running, ...fields }));
}

const delivered = (folder, id) => writeFileSync(join(folder, "jobs", id, "delivered"), new Date().toISOString());

/** A tool call and its result as Claude Code records them in the transcript, the result being the server's JSON text. */
function call(transcript, name, result) {
  const id = "toolu_" + Math.random().toString(36).slice(2);
  const lines = [
    { type: "assistant", message: { role: "assistant", content: [{ type: "tool_use", id, name, input: {} }] } },
    { type: "user", message: { role: "user", content: [{ type: "tool_result", tool_use_id: id, content: [{ type: "text", text: JSON.stringify(result, null, 2) }] }] } },
  ];
  writeFileSync(transcript, lines.map((line) => JSON.stringify(line) + "\n").join(""), { flag: "a" });
}

function run(event, input, env) {
  const printed = execFileSync(process.execPath, [hook, event], { input: JSON.stringify(input), env, encoding: "utf8" });
  return printed.trim() ? JSON.parse(printed) : null;
}

const stop = (s, fields = {}) => run("stop", { session_id: "s1", transcript_path: s.transcript, stop_hook_active: false, background_tasks: [], ...fields }, s.env);

test("SessionStart adds the short instructions as context", () => {
  const answer = run("session-start", { session_id: "s1", source: "startup" }, setUp().env);
  assert.equal(answer.hookSpecificOutput.hookEventName, "SessionStart");
  assert.match(answer.hookSpecificOutput.additionalContext, /wait_command.*run_in_background/);
  assert.ok(answer.hookSpecificOutput.additionalContext.length < 400, "cheap in tokens");
});

test("Stop lets a session through when it delegated nothing, or has no transcript", () => {
  const s = setUp();
  job(s.folder, "jother1", "completed");
  assert.equal(stop(s), null);
  assert.equal(stop(s, { transcript_path: join(s.folder, "missing.jsonl") }), null);
  assert.equal(run("stop", {}, s.env), null, "no input at all");
});

test("Stop blocks while a delegated job's report is unread, once per state, and again when another job ends", () => {
  const s = setUp();
  job(s.folder, "ja1", "completed");
  job(s.folder, "ja2", "running");
  call(s.transcript, DELEGATE, { job_id: "ja1", status: "running" });
  call(s.transcript, DELEGATE, { job_id: "ja2", status: "running" });
  const waiting = [{ id: "b1", type: "shell", status: "running", description: "wait", command: `'node' '/x/delegate.mjs' 'wait' 'ja2'` }];

  const first = stop(s, { background_tasks: waiting });
  assert.equal(first.decision, "block");
  assert.match(first.reason, /reports are unread: ja1\./);
  assert.match(first.reason, /'wait' 'ja1' \(it returns at once\)/);
  assert.doesNotMatch(first.reason, /ja2/, "a job with a background wait on it is followed");

  assert.equal(stop(s, { stop_hook_active: true, background_tasks: waiting }), null, "Claude saw it and chose to stop: no loop");
  assert.equal(stop(s, { background_tasks: waiting }).decision, "block", "a new turn that ends with it unread is told again");

  job(s.folder, "ja2", "failed");
  const again = stop(s, { stop_hook_active: true });
  assert.match(again.reason, /unread: ja1, ja2\./, "a job that ended since is new");

  delivered(s.folder, "ja1");
  delivered(s.folder, "ja2");
  assert.equal(stop(s, { stop_hook_active: true }), null, "nothing unread");
});

test("Stop tells Claude to start a background wait for a running job nothing will wake it for", () => {
  const s = setUp();
  job(s.folder, "jr1", "running", { timeout_seconds: 7000 });
  call(s.transcript, "mcp__ai-meter-delegate__delegate", { job_id: "jr1", status: "running" });
  const answer = stop(s);
  assert.match(answer.reason, /still run with nothing to wake you when they end: jr1\./);
  assert.match(answer.reason, /'wait' 'jr1' with Bash, run_in_background: true and timeout: 7200000, then end your turn/);
  const waiting = [{ id: "b1", type: "shell", status: "running", description: "wait", command: answer.reason.match(/Run (.+?) with Bash/)[1] }];
  assert.equal(stop(s, { background_tasks: waiting }), null);
});

test("Stop counts only the jobs this session's delegate calls started", () => {
  const s = setUp();
  job(s.folder, "jmine", "completed");
  job(s.folder, "jtheirs", "completed");
  call(s.transcript, DELEGATE, { job_id: "jmine", status: "running" });
  call(s.transcript, "mcp__plugin_ai-meter_ai-meter-delegate__delegate_status", { jobs: [{ job_id: "jtheirs" }, { job_id: "jmine" }] });
  call(s.transcript, "mcp__other__delegate_task", { job_id: "jtheirs" });
  assert.match(stop(s).reason, /unread: jmine\./);
  call(s.transcript, DELEGATE, { job_id: "jremoved", status: "running" });
  assert.match(stop(s).reason, /unread: jmine\./, "a job removed from disk is skipped");
});

test("a background wait outlasts the job's own timeout, within Bash's two-hour limit", () => {
  assert.equal(backgroundTimeout([{ timeout_seconds: 1200 }]), 1500000);
  assert.equal(backgroundTimeout([{ timeout_seconds: 60 }, { timeout_seconds: 600 }]), 900000);
  assert.equal(backgroundTimeout([{ timeout_seconds: 7000 }]), 7200000);
});
