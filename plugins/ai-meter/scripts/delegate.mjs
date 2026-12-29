#!/usr/bin/env node
// Command line for the delegation jobs, for a terminal and for the background worker the MCP server starts.
//
//   node delegate.mjs start --workspace <folder> [--mode modify] [--service s] [--model m] [--effort e] [--runtime r] [--where w]
//                           [--managed true|false] [--allow-best-effort true] [--allow-free-tier true]
//                           [--allow-plan <service> --coordinator <service>] [--timeout <seconds>] [--wait <seconds>]
//                                                                        the task is read from stdin
//   node delegate.mjs result <job> [--wait <seconds>]
//   node delegate.mjs status
//   node delegate.mjs cancel <job>
//   node delegate.mjs wait <job>... [--timeout <seconds>]               ends as soon as one of the jobs ends, with
//                                                                        their reports; for a coordinator that wakes
//                                                                        when a background command ends
//   node delegate.mjs candidates [--service s] [--include-best-effort true] [--include-free-tier true]
//                           [--include-plan true] [--coordinator <service>]
//   node delegate.mjs run-job <job>                                       the worker; not for direct use
//
// Every command prints JSON.

import * as jobs from "./lib/jobs.mjs";
import { withMeter } from "./lib/meter.mjs";
import * as report from "./lib/report.mjs";

const FLAGS = ["include_best_effort", "allow_best_effort", "include_free_tier", "allow_free_tier", "include_plan", "allow_plan", "managed"];

/** The --options, by name, and the other arguments. A flag without a value, as in "--include-plan --service x", is true. */
function options(args) {
  const named = {};
  const positional = [];
  for (let i = 0; i < args.length; i++) {
    if (!args[i].startsWith("--")) {
      positional.push(args[i]);
      continue;
    }
    const name = args[i].slice(2).replace(/-/g, "_");
    const bare = FLAGS.includes(name) && (args[i + 1] === undefined || args[i + 1].startsWith("--"));
    named[name] = bare ? "true" : args[++i];
  }
  if (named.min_context) named.min_context = Number(named.min_context);
  // allow_plan also takes the plan's service, so it goes on as it was written.
  for (const flag of FLAGS) if (flag in named && flag !== "allow_plan") named[flag] = named[flag] === "true";
  return { named, positional };
}

async function readStdin() {
  let data = "";
  process.stdin.setEncoding("utf8");
  for await (const chunk of process.stdin) data += chunk;
  return data;
}

async function main() {
  const [command, ...rest] = process.argv.slice(2);
  const { named, positional } = options(rest);
  const wait = Number(named.wait) || 0;
  switch (command) {
    case "run-job":
      return void (await jobs.runJob(positional[0]));
    case "start": {
      const job = jobs.start({ ...named, timeout_seconds: named.timeout, task: await readStdin(), client: named.client || "terminal" });
      return report.full(await jobs.wait(job.id, wait), jobs.root());
    }
    case "result":
      return report.full(await jobs.wait(positional[0], wait), jobs.root());
    case "status":
      return { jobs: jobs.list().map(report.brief) };
    case "cancel":
      return report.full(await jobs.cancel(positional[0]), jobs.root());
    case "wait": {
      if (!positional.length) throw new Error("wait needs one or more job ids.");
      // Without --timeout it waits as long as a job can last: every job ends by its own timeout at the latest.
      const found = await jobs.waitAny(positional, Number(named.timeout) || jobs.MAXIMUM_TIMEOUT_SECONDS + 600);
      const ended = found.filter(jobs.hasEnded);
      // The reports count as read once printed (see the end of this file).
      delivered = ended.map((job) => job.id);
      return { ended: ended.map((job) => report.full(job, jobs.root())), running: found.filter((job) => !jobs.hasEnded(job)).map(report.brief) };
    }
    case "candidates":
      return report.candidates(await withMeter((meter) => meter.call("list_candidates", { tools: true, ...named })));
    default:
      throw new Error("Commands: start, result, status, cancel, wait, candidates.");
  }
}

let delivered = [];   // Jobs whose ended report the wait command prints: marked read once it is written.

main().then(
  (result) => result !== undefined && process.stdout.write(JSON.stringify(result, null, 2) + "\n", (error) => !error && delivered.forEach(jobs.markDelivered)),
  (error) => {
    console.error(error.message);
    process.exitCode = 1;
  },
);
