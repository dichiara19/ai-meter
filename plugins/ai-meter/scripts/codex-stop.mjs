// A synchronous Stop hook can continue the current turn once. It cannot wake an idle thread.
// Give Codex references only. The normal tools return the reports and mark them as read.
import { readFileSync } from "node:fs";
import { hasEnded, undelivered } from "./lib/jobs.mjs";

function reminder(input) {
  const { hook_event_name, session_id, stop_hook_active } = input;
  if (hook_event_name !== "Stop" || stop_hook_active || typeof session_id !== "string" || !session_id) return;

  const pending = undelivered("codex:" + session_id, { includeRunning: true })
    .filter((job) => /^j[a-z0-9]+$/.test(job.id));
  const ended = pending.filter(hasEnded).map((job) => job.id);
  const running = pending.filter((job) => !hasEnded(job)).map((job) => job.id);
  if (!pending.length) return;

  const lines = ["AI Meter delegation is outstanding in this thread."];
  if (ended.length) lines.push("Read each unread report with delegate_result for " + ended.slice(0, 20).join(", ") + ". Check ended_jobs for more.");
  if (running.length) lines.push("For still needed jobs call delegate_wait with job_ids " + JSON.stringify(running) + " and follow next. Do not poll.");
  return { decision: "block", reason: lines.join(" ") };
}

try {
  const output = reminder(JSON.parse(readFileSync(0, "utf8")));
  if (output) console.log(JSON.stringify(output));
} catch {
  // A malformed event or unreadable job must never prevent Codex from stopping.
}
