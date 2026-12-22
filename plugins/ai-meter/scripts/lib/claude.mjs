// What Claude Code needs to follow a delegated job without polling, shared by the MCP server (the next step of a
// running job) and the plugin's hooks (scripts/claude-hook.mjs).
//
// Claude Code wakes when a background Bash command ends and reads its output as a new turn. The wait command
// (delegate.mjs wait) ends when a job does and prints its report, so it is that command, run in the background, that
// tells Claude a job ended. A background command has a time limit in unattended sessions (claude -p, the Agent SDK),
// 30 minutes unless the call sets timeout, at most two hours: the next step names a timeout that outlasts the job.

import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const BACKGROUND_LIMIT_MS = 2 * 60 * 60 * 1000;   // The most Claude Code's Bash tool allows a background command.
const SETTLING_SECONDS = 300;   // A job's own timeout starts with its worker; ending and settling it take a little more.
const cli = join(dirname(fileURLToPath(import.meta.url)), "..", "delegate.mjs");

/** A single-quoted word for a POSIX shell: Claude Code's Bash tool, Git Bash on Windows included, and Antigravity's shell. */
const quoted = (word) => "'" + String(word).replace(/'/g, "'\\''") + "'";

/** The command that ends as soon as one of these jobs ends and prints the reports of those that ended, for any coordinator. */
export const waitCommand = (ids) => [process.execPath, cli, "wait", ...ids].map(quoted).join(" ");

/** Bash's timeout, in milliseconds, for a background wait on these jobs: past the longest one's own timeout. */
export function backgroundTimeout(jobs) {
  const longest = Math.max(...jobs.map((job) => Number(job.timeout_seconds) || 0));
  return Math.min((longest + SETTLING_SECONDS) * 1000, BACKGROUND_LIMIT_MS);
}

/** The next step of a running job, for Claude Code. */
export const next = (job) =>
  `Run wait_command as a background command: Bash with run_in_background: true and timeout: ${backgroundTimeout([job])}. ` +
  "It ends when the job does and prints its report, which wakes you. Meanwhile continue other work, or end your turn. " +
  "Do not call delegate_result or delegate_wait in a loop, and do not sleep or use Monitor or ScheduleWakeup for it.";
