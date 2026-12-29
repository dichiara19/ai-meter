// Delegation on subscription plans (ADR 0003): the clean environment, the sign-in check, the coordinator's service,
// the readers of Claude Code's and Codex's events (replaying runs recorded live on 2026-11-12) and whole jobs with a
// fake AI Meter. Run with node --test plugins/ai-meter/tests

import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, mkdtempSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { readerFor, summarise } from "../scripts/lib/agents.mjs";
import * as jobs from "../scripts/lib/jobs.mjs";
import { checkSignIn, cleanEnvironment, coordinatorOf, coordinatorService, judge, planConsent } from "../scripts/lib/plan.mjs";
import * as report from "../scripts/lib/report.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const agent = join(here, "fixtures", "fake-agent.mjs");
const codex = { service: "openai", model: "gpt-a", runtime: { name: "codex", where: "wsl" }, pool: "openai:plan", billing: "included_in_plan" };
const claude = { service: "claude", model: "sonnet", runtime: { name: "claude", where: "wsl" }, pool: "claude:plan", billing: "included_in_plan" };
const free = { service: "openrouter", model: "z/large:free", runtime: { name: "pi", where: process.platform === "win32" ? "windows" : "wsl" }, pool: "openrouter:free", billing: "free" };
const antigravity = { service: "antigravity", model: "gemini-4-hydrogen-low", runtime: { name: "antigravity", where: "wsl" }, pool: "antigravity:plan", billing: "included_in_plan" };

function setUp(scenario) {
  const folder = mkdtempSync(join(tmpdir(), "ai-meter-plan-"));
  process.env.AI_METER_JOBS = join(folder, "jobs");
  process.env.AI_METER_RELAY = JSON.stringify([process.execPath, join(here, "fixtures", "fake-meter.mjs")]);
  process.env.FAKE_METER_SCENARIO = JSON.stringify({ env_file: join(folder, "agent-env.json"), ...scenario });
  process.env.FAKE_METER_LOG = join(folder, "meter.jsonl");
  process.env.AI_METER_PLACE = process.platform === "win32" ? "windows" : "wsl";
  const workspace = join(folder, "workspace");
  execFileSync("git", ["init", "-q", workspace]);
  return {
    workspace,
    agentEnvironment: () => JSON.parse(readFileSync(join(folder, "agent-env.json"), "utf8")),
    agentStarted: () => existsSync(join(folder, "agent-env.json")),
    calls: () => (existsSync(process.env.FAKE_METER_LOG) ? readFileSync(process.env.FAKE_METER_LOG, "utf8").trim().split("\n").map((l) => JSON.parse(l)) : []),
  };
}

/** Feed a recorded run to a reader, as the worker does, and sum it up. */
function replay(runtime, exitCode = 0, transform = (events) => events) {
  const events = readFileSync(join(here, "fixtures", runtime + "-plan.jsonl"), "utf8").trim().split("\n").map((l) => JSON.parse(l));
  const reader = readerFor(runtime, "job1");
  for (const event of transform(events)) reader.feed(event);
  return { reader, summary: summarise(reader, exitCode, reader.paid ? "paid" : null) };
}

test("a plan agent's environment keeps only what a program needs, never API keys or the coordinator's session", () => {
  const base = {
    HOME: "/home/me", USER: "me", PATH: "/home/me/bin:/usr/bin", LANG: "C.UTF-8",
    ANTHROPIC_API_KEY: "sk-ant-x", ANTHROPIC_BASE_URL: "https://proxy.example", ANTHROPIC_AUTH_TOKEN: "t", CLAUDE_CODE_OAUTH_TOKEN: "o",
    CLAUDE_CODE_USE_BEDROCK: "1", CLAUDECODE: "1", CLAUDE_CODE_ENTRYPOINT: "cli", CLAUDE_CODE_SSE_PORT: "1234",
    OPENAI_API_KEY: "sk-x", OPENAI_BASE_URL: "https://proxy.example", CODEX_API_KEY: "sk-y", CODEX_HOME: "/elsewhere", AWS_BEARER_TOKEN_BEDROCK: "b",
    GEMINI_API_KEY: "AIza-x", AGY_ADC_AUTH: "1",
    WSLENV: "ANTHROPIC_API_KEY/u", NODE_OPTIONS: "--require x", SOMETHING_ELSE: "y",
  };
  const linux = cleanEnvironment({ PATH: "/home/me/.local/bin:/usr/bin", FAKE: "1", ANTHROPIC_API_KEY: "from-the-description" }, base, "linux");
  assert.deepEqual(Object.keys(linux).sort(), ["FAKE", "HOME", "LANG", "PATH", "USER"]);
  assert.equal(linux.PATH, "/home/me/.local/bin:/usr/bin", "the agent's PATH from its description wins");

  const windows = cleanEnvironment({}, { SystemRoot: "C:\\Windows", USERPROFILE: "C:\\Users\\me", Path: "C:\\tools", OPENAI_API_KEY: "sk-x", APPDATA: "a" }, "win32");
  assert.deepEqual(windows, { SystemRoot: "C:\\Windows", USERPROFILE: "C:\\Users\\me", APPDATA: "a", PATH: "C:\\Windows\\System32" });
});

test("the sign-in check accepts only a plan sign-in, and reads nothing else of the output", async () => {
  const claudeCheck = { program: process.execPath, arguments: [agent, "signin", "claude", "plan"], json_field: "authMethod", expect: "claude.ai" };
  assert.deepEqual(await checkSignIn(claudeCheck, process.env), { ok: true });
  const onKey = await checkSignIn({ ...claudeCheck, arguments: [agent, "signin", "claude", "apikey"] }, process.env);
  assert.equal(onKey.ok, false);
  assert.match(onKey.reason, /api_key, not claude\.ai/);
  assert.doesNotMatch(onKey.reason, /example\.invalid/, "the account's email must not reach the report");

  const codexCheck = { program: process.execPath, arguments: [agent, "signin", "codex", "plan"], text: "Logged in using ChatGPT" };
  assert.deepEqual(await checkSignIn(codexCheck, process.env), { ok: true }, "Codex writes its status to stderr");
  const codexOnKey = await checkSignIn({ ...codexCheck, arguments: [agent, "signin", "codex", "apikey"] }, process.env);
  assert.equal(codexOnKey.ok, false);
  assert.doesNotMatch(codexOnKey.reason, /sk-proj/);

  assert.equal((await checkSignIn(null, process.env)).ok, false, "no check means no plan agent");
  assert.equal((await checkSignIn({ program: join(here, "missing-program"), arguments: [] }, process.env)).ok, false);
  assert.equal(judge({ json_field: "authMethod", expect: "claude.ai" }, "not json", "").ok, false);
});

test("a status command that failed is no sign-in, even when it prints the text looked for", async () => {
  const failing = (code, check) => checkSignIn({ program: process.execPath, arguments: ["-e", code], ...check }, process.env);
  const google = { text: "(Google OAuth)" };
  assert.deepEqual(await failing('console.log("Signed in (Google OAuth).")', google), { ok: true });
  for (const code of ['console.log("Signed in (Google OAuth)."); process.exit(1)', 'console.error("error: the token for (Google OAuth) expired"); process.exit(1)']) {
    const result = await failing(code, google);
    assert.equal(result.ok, false, code);
    assert.match(result.reason, /exit code 1/);
  }
  assert.equal((await failing('console.log(JSON.stringify({ authMethod: "claude.ai" })); process.exit(2)', { json_field: "authMethod", expect: "claude.ai" })).ok, false);
  assert.match((await failing('console.log("(Google OAuth)"); setTimeout(() => process.kill(process.pid, "SIGKILL"), 200); setInterval(() => {}, 1000)', google)).reason, /check failed/);
});

test("a coordinator that names itself is recognised by any of its names, and an empty name leaves its client's", () => {
  for (const name of ["openai", " OpenAI ", "chatgpt", "Codex", "codex-mcp-client"]) assert.equal(coordinatorService(name, "claude-code"), "openai", name);
  for (const name of ["agy", "antigravity-client"]) assert.equal(coordinatorService(name, "claude-code"), "antigravity", name);
  for (const name of [undefined, null, "", "  "]) assert.equal(coordinatorService(name, "codex"), "openai", "an empty name must not hide the client's own plan");
  assert.equal(coordinatorService("cursor", "claude-code"), "cursor", "another service is passed on for AI Meter to judge");
  assert.equal(coordinatorService("", "unknown"), null);
});

test("allow_plan names a plan, or says yes or no", () => {
  for (const no of [undefined, null, "", false, "false"]) assert.equal(planConsent(no), false);
  for (const yes of [true, "true", " True "]) assert.equal(planConsent(yes), true);
  assert.equal(planConsent("openai"), "openai");
  assert.equal(planConsent("ChatGPT"), "openai");
  assert.equal(planConsent("Claude"), "claude");
});

test("the coordinator's service comes from its client name", () => {
  assert.equal(coordinatorOf("claude-code"), "claude");
  assert.equal(coordinatorOf("codex-mcp-client"), "openai");
  assert.equal(coordinatorOf("antigravity-client"), "antigravity");
  assert.equal(coordinatorOf("unknown"), null);
  assert.equal(coordinatorOf(undefined), null);
});

test("Claude Code's recorded run gives the answer, requests, tokens, its read and the plan's windows after it", () => {
  const { summary } = replay("claude");
  assert.equal(summary.outcome, "completed");
  assert.equal(summary.answer, "Plan delegation probe");
  assert.equal(summary.requests, 2, "two assistant messages with distinct ids");
  assert.equal(summary.input_tokens, 4 + 1929 + 8206);
  assert.equal(summary.output_tokens, 164);
  assert.equal(summary.paid_request, false);
  assert.equal(summary.cost, 0, "the result's total_cost_usd is what the API would charge, not a charge to the plan");
  assert.deepEqual(summary.activity.calls.map((c) => c.tool), ["read"]);
  assert.deepEqual(summary.plan_after.map((w) => [w.window, w.remaining_percent]), [["5h", 33], ["7d", 77]]);
});

test("Claude Code on an API key, or using extra usage, is billed: the reader stops it", () => {
  const onKey = replay("claude", 0, (events) => [{ ...events[0], apiKeySource: "ANTHROPIC_API_KEY" }]);
  assert.equal(onKey.reader.paid, true);
  assert.equal(onKey.summary.outcome, "failed");
  assert.match(onKey.summary.error, /API key \(ANTHROPIC_API_KEY\)/);

  const overage = replay("claude", 0, (events) => [events[0], { type: "rate_limit_event", rate_limit_info: { status: "allowed", isUsingOverage: true } }]);
  assert.equal(overage.reader.paid, true);
  assert.match(overage.summary.error, /extra usage/);
});

test("a Claude Code result without success fails with its message, and a reached limit counts as a rate limit", () => {
  const { summary } = replay("claude", 0, (events) => [events[0], { type: "rate_limit_event", rate_limit_info: { status: "rejected" } },
    { type: "result", subtype: "success", is_error: true, result: "Claude AI usage limit reached" }]);
  assert.equal(summary.outcome, "failed");
  assert.equal(summary.error, "Claude AI usage limit reached");
  assert.equal(summary.rate_limited, 2, "the rejected window and the error both count");
  assert.match(replay("claude", 0, (events) => events.slice(0, 3)).summary.error, /without its result event/);
});

test("Codex's recorded run gives the answer, tokens and its command; its requests are unknown", () => {
  const { summary } = replay("codex");
  assert.equal(summary.outcome, "completed");
  assert.equal(summary.answer, "Plan delegation probe");
  assert.equal(summary.requests, null, "Codex does not report its requests");
  assert.equal(summary.input_tokens, 36802);
  assert.equal(summary.output_tokens, 46);
  assert.deepEqual(summary.activity.commands.map((c) => [c.ok, c.exit_code]), [[true, 0]]);
  assert.match(summary.activity.commands[0].command, /head -n 1 hello\.txt/);

  const failed = replay("codex", 1, (events) => [events[0], { type: "turn.failed", error: { message: "You've hit your usage limit." } }]);
  assert.equal(failed.summary.outcome, "failed");
  assert.equal(failed.summary.rate_limited, 1);
  assert.match(replay("codex", 0, (events) => events.slice(0, 4)).summary.error, /turn\.completed/);
});

test("a plan task from Claude Code runs Codex on the ChatGPT plan with a clean environment and reports the window it drew on", async () => {
  const { workspace, calls, agentEnvironment } = setUp({ candidates: [codex] });
  process.env.OPENAI_API_KEY = "sk-must-not-reach-the-agent";
  process.env.ANTHROPIC_API_KEY = "sk-ant-must-not-reach-the-agent";
  let job;
  try {
    job = await jobs.wait(jobs.start({ task: "first line?", workspace, client: "claude-code", allow_plan: true }).id, 20);
  } finally {
    delete process.env.OPENAI_API_KEY;
    delete process.env.ANTHROPIC_API_KEY;
  }

  assert.equal(job.status, "completed", job.error);
  assert.equal(job.summary.answer, "Plan delegation probe");
  const listed = calls().find((c) => c.tool === "list_candidates").arguments;
  assert.equal(listed.include_plan, true);
  assert.equal(listed.coordinator, "claude", "Claude Code's own plan must be named so AI Meter leaves it out");
  assert.equal(calls().find((c) => c.tool === "describe_dispatch").arguments.coordinator, "claude");
  assert.equal(calls().find((c) => c.tool === "claim_capacity").arguments.coordinator, "claude");

  const env = agentEnvironment();
  for (const name of ["OPENAI_API_KEY", "ANTHROPIC_API_KEY", "AI_METER_JOBS", "FAKE_METER_SCENARIO", "AI_METER_RELAY"]) assert.equal(env[name], undefined, name + " reached the agent");
  assert.equal(env.FAKE_AGENT_MODE, "read_only", "the description's own variables are kept");

  const full = report.full(job, jobs.root());
  assert.equal(full.candidate.billing, "included_in_plan");
  assert.equal(full.plan.service, "openai");
  assert.equal(full.plan.window, "5h");
  assert.deepEqual(full.plan.before, [{ window: "5h", remaining_percent: 60, reserve_percent: 40, resets_at: "2026-11-02T15:00:00+01:00" }]);
  assert.deepEqual(full.plan.after, [{ window: "5h", remaining_percent: 55, resets_at: "2026-11-02T15:00:00+01:00", source: "ai_meter", read_at: "2026-11-02T14:00:00+01:00" }],
    "Codex does not report the windows: AI Meter reads them again");
  assert.match(full.plan.note, /not billed/);
  assert.equal(calls().find((c) => c.tool === "release_capacity").arguments.requests, null);
});

test("Claude Code's own windows are the room after the task, without asking AI Meter again", async () => {
  const { workspace, calls } = setUp({ candidates: [claude] });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "codex-mcp-client", allow_plan: true }).id, 20);
  assert.equal(job.status, "completed", job.error);
  assert.equal(calls().find((c) => c.tool === "list_candidates").arguments.coordinator, "openai");
  assert.deepEqual(job.plan_after.map((w) => w.source), ["agent", "agent"]);
  assert.equal(calls().some((c) => c.tool === "get_limits"), false);
});

test("a plan task's room after is that of the windows its model draws on, not another group's", async () => {
  const reset = "2026-11-02T15:00:00+01:00";
  const { workspace } = setUp({
    candidates: [antigravity],
    plan_windows: [{ window: "5h", models: "Gemini", remaining_percent: 82, reserve_percent: 40, resets_at: reset }, { window: "7d", models: "Gemini", remaining_percent: 91, reserve_percent: 25, resets_at: reset }],
    limits: [
      { name: "Session 5 h Gemini", kind: "5h", window: "5h", models: "Gemini", used_percent: 20, remaining_percent: 80, resets_at: reset },
      // The first weekly window is the other group's: its kind alone would pass for the task's.
      { name: "Week Claude + GPT", kind: "7d", window: "7d", models: "Claude + GPT", used_percent: 100, remaining_percent: 0, resets_at: reset },
      { name: "Week Gemini", kind: "m", window: "7d", models: "Gemini", used_percent: 10.04, remaining_percent: 0, capped_by: "x", resets_at: reset },
    ],
    read_at: "2999-01-01T00:00:00+01:00",
  });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code", allow_plan: true }).id, 20);
  assert.equal(job.status, "completed", job.error);
  const { plan } = report.full(job, jobs.root());
  assert.deepEqual(plan.after.map((w) => [w.window, w.models, w.remaining_percent]), [["5h", "Gemini", 80], ["7d", "Gemini", 90]]);
  assert.doesNotMatch(plan.note, /older than the end/);
});

test("a task on a free pool reports its billing and the room before and after it", async () => {
  const headroom = { blocking: null, can_start_now: true, max_new_jobs_now: 1, leased: 0, remaining_share: 0.76, binding_limit: "requests_per_day", remaining: 38, limit: 50 };
  const { workspace, calls } = setUp({
    candidates: [free], headroom, read_at: "2999-01-01T00:00:00+01:00",
    free_pools: [{ pool: "other:free", ...headroom, remaining: 1 }, { pool: "openrouter:free", ...headroom, remaining_share: 0.7, remaining: 35 }],
  });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code" }).id, 20);
  assert.equal(job.status, "completed", job.error);
  const full = report.full(job, jobs.root());
  assert.equal(full.candidate.billing, "free");
  assert.deepEqual(full.room.before, { remaining_share: 0.76, binding_limit: "requests_per_day", remaining: 38, limit: 50 });
  assert.deepEqual(full.room.after, { remaining_share: 0.7, binding_limit: "requests_per_day", remaining: 35, limit: 50, read_at: "2999-01-01T00:00:00+01:00" });
  assert.doesNotMatch(full.room.note, /older than the end/);
  const order = calls().map((c) => c.tool);
  assert.ok(order.indexOf("release_capacity") < order.indexOf("get_limits"), "the slot is freed before the room is read again");
});

test("a room read before the task ended says so, and an unknown room is never made up", async () => {
  const headroom = { blocking: null, leased: 0, remaining_share: 0.5, binding_limit: "requests_per_day", remaining: 25, limit: 50 };
  const early = setUp({ candidates: [free], headroom, free_pools: [{ pool: "openrouter:free", ...headroom }] });
  const stale = await jobs.wait(jobs.start({ task: "x", workspace: early.workspace, client: "claude-code" }).id, 20);
  assert.match(report.full(stale, jobs.root()).room.note, /older than the end of this task/);

  const unknown = setUp({ candidates: [free], headroom: { blocking: null, leased: 0 } });
  const job = await jobs.wait(jobs.start({ task: "x", workspace: unknown.workspace, client: "claude-code" }).id, 20);
  const { room } = report.full(job, jobs.root());
  assert.equal(room.before, null);
  assert.equal(room.after, undefined);
  assert.match(room.note, /does not report/);
  assert.equal(unknown.calls().some((c) => c.tool === "get_limits"), false, "nothing to compare: the service is not asked");
});

test("a reading that fails after the task leaves the room after out, and the task completed", async () => {
  const { workspace } = setUp({ candidates: [free], headroom: { remaining_share: 0.5, binding_limit: "requests_per_day", remaining: 25, limit: 50 }, limits: [], free_pools: [] });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code" }).id, 20);
  assert.equal(job.status, "completed", job.error);
  assert.equal(report.full(job, jobs.root()).room.after, undefined);
});

test("delegate_candidates says which facts of a local model nobody has confirmed", () => {
  const found = report.candidates({
    candidates: [{ service: "qwen4-locale", model: "qwen4", runtime: { name: "pi", where: "wsl" }, pool: "local:8800", billing: "local", local: { server: "llama-swap", port: 8800, unverified: ["tools"], note: "n" } }],
    pools: [], excluded: [], runtimes: {},
  });
  assert.equal(found.candidates[0].billing, "local");
  assert.deepEqual(found.candidates[0].local, { server: "llama-swap", unverified: ["tools"] });
});

test("a plan agent signed in with an API key is skipped before its lease, and never started", async () => {
  const { workspace, calls, agentStarted } = setUp({ candidates: [codex], sign_in: { codex: "apikey" } });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code", allow_plan: true }).id, 20);
  assert.equal(job.status, "failed");
  assert.match(job.skipped[0].reason, /API key/);
  assert.equal(calls().some((c) => c.tool === "claim_capacity"), false);
  assert.equal(agentStarted(), false);
});

test("Claude Code that turns to extra usage is stopped, and the task fails with why", async () => {
  const { workspace, calls } = setUp({ candidates: [claude], behaviour: { claude: "overage" } });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "codex", allow_plan: true }).id, 30);
  assert.equal(job.status, "failed");
  assert.match(job.error, /Stopped: Claude's extra usage/);
  assert.equal(job.summary.paid_request, true);
  assert.equal(calls().find((c) => c.tool === "release_capacity").arguments.outcome, "failed");
  const { note } = report.full(job, jobs.root()).plan;
  assert.match(note, /billed past the claude plan/);
  assert.doesNotMatch(note, /not billed/, "a report must not deny the charge it reports");
});

test("the user's agreement to one plan never sends the task to another", async () => {
  const place = [{ name: "x", where: "wsl" }];
  const plans = (openai, google) => [
    { service: "openai", runtime: "codex", places: place, status: openai ? "unavailable" : "ready", ...(openai ? { reason: openai } : {}), models: [], windows: [] },
    { service: "antigravity", runtime: "antigravity", places: place, status: google ? "unavailable" : "ready", ...(google ? { reason: google } : {}), models: [], windows: [] },
    { service: "claude", runtime: "claude", places: place, status: "unavailable", reason: "same_plan_as_coordinator", models: [], windows: [] },
  ];
  const run = async (scenario, options) => {
    const { workspace, calls } = setUp(scenario);
    const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code", ...options }).id, 20);
    return { job, claimed: calls().filter((c) => c.tool === "claim_capacity").map((c) => c.arguments.service) };
  };

  // AI Meter puts OpenAI first; the user agreed to Google's plan.
  const named = await run({ candidates: [codex, antigravity], plans: plans() }, { allow_plan: "antigravity" });
  assert.equal(named.job.status, "completed", named.job.error);
  assert.deepEqual(named.claimed, ["antigravity"]);

  // Theirs is signed in with an API key, or refuses the lease, or has no room left: the task stops and says what to ask.
  const signedOut = await run({ candidates: [antigravity, codex], plans: plans(), sign_in: { antigravity: "apikey" } }, { allow_plan: "antigravity" });
  const refused = await run({ candidates: [antigravity, codex], plans: plans(), refuse: ["antigravity:plan"] }, { allow_plan: "antigravity" });
  const full = await run({ candidates: [codex], plans: plans(null, "plan_reserve") }, { allow_plan: "antigravity" });
  for (const { job, claimed } of [signedOut, refused, full]) {
    assert.equal(job.status, "failed");
    assert.equal(claimed.includes("openai"), false, "the task went to a plan the user was not asked about");
    assert.match(job.error, /agreement, named in allow_plan, .*openai/);
  }

  // true names no plan: with two in play it uses none, even when only one has room now.
  const vague = await run({ candidates: [codex], plans: plans(null, "plan_reserve") }, { allow_plan: true });
  assert.equal(vague.job.status, "failed");
  assert.deepEqual(vague.claimed, []);
  assert.match(vague.job.error, /does not say which plan .*openai or antigravity/);
  const only = await run({ candidates: [codex], plans: plans(null, "plan_off_in_settings") }, { allow_plan: true });
  assert.equal(only.job.status, "completed", only.job.error);

  // Local and free models are still tried first.
  assert.deepEqual((await run({ candidates: [free, antigravity], plans: plans() }, { allow_plan: "antigravity" })).claimed, ["openrouter"]);
});

test("every plan's room is shown without asking for plans, and a job that found nothing says which plan could take it", async () => {
  const windows = [{ window: "5h", remaining_percent: 62, reserve_percent: 40, resets_at: "2026-11-02T15:00:00+01:00" }];
  const plans = [
    { service: "openai", runtime: "codex", places: [{ name: "codex", where: "wsl" }], status: "needs_agreement", models: ["gpt-a"], read_at: "2026-11-02T14:00:00+01:00", windows },
    { service: "claude", runtime: "claude", places: [], status: "unavailable", reason: "same_plan_as_coordinator", models: [], read_at: null, windows: [] },
  ];
  assert.deepEqual(report.candidates({ candidates: [], excluded: [], runtimes: {}, plans }).plans, plans);
  assert.equal("plans" in report.candidates({ candidates: [], excluded: [], runtimes: {} }), false, "an older AI Meter reports none");

  const { workspace, calls } = setUp({ plans });
  const job = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code" }).id, 20);
  assert.equal(job.status, "failed");
  assert.match(job.error, /user's agreement, named in allow_plan, .* room: openai; see plans/);
  assert.deepEqual(report.full(job, jobs.root()).plans, plans);
  assert.equal(calls().some((c) => c.tool === "claim_capacity"), false, "showing a plan never uses it");

  // Agreed to already: there is nothing left to propose.
  const agreed = await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code", allow_plan: true }).id, 20);
  assert.doesNotMatch(agreed.error, /agreement/);
});

test("without allow_plan the plugin does not ask for plans", async () => {
  const { workspace, calls } = setUp({ candidates: [] });
  await jobs.wait(jobs.start({ task: "x", workspace, client: "claude-code" }).id, 20);
  const listed = calls().find((c) => c.tool === "list_candidates").arguments;
  assert.equal(listed.include_plan, undefined);
});

test("delegate_candidates keeps a plan candidate's billing and windows", () => {
  const found = report.candidates({
    candidates: [{ ...codex, plan: { windows: [{ window: "5h" }], binding_window: "5h", expiring: true, read_at: "x" }, rank: { why: "Included in the openai plan" } }],
    pools: [], excluded: [{ service: "claude", reason: "same_plan_as_coordinator", models: ["sonnet"], count: 1 }, { service: "claude", reason: "plan_reserve", models: ["opus"], count: 1 }],
    runtimes: {},
  });
  assert.equal(found.candidates[0].billing, "included_in_plan");
  assert.deepEqual(found.candidates[0].plan, { windows: [{ window: "5h" }], binding_window: "5h", expiring: true });
  assert.equal(found.excluded[0].models, undefined);
  assert.deepEqual(found.excluded[1].models, ["opus"], "a plan below its reserve comes back at a reset: its models are named");
});

test("Antigravity CLI's recorded run gives the answer, requests, tokens and tool activity", () => {
  const { summary } = replay("antigravity");
  assert.equal(summary.outcome, "completed");
  assert.equal(summary.answer, "Plan delegation probe");
  assert.equal(summary.requests, 2, "two distinct agent_response steps");
  assert.equal(summary.input_tokens, 34977 + 30325, "input plus cache_read tokens");
  assert.equal(summary.output_tokens, 177, "thinking_tokens is already part of output_tokens");
  assert.equal(summary.paid_request, false);
  assert.equal(summary.cost, 0);
  assert.deepEqual(summary.activity.calls.map((c) => [c.tool, c.args]), [["read", "{folder}/hello.txt"]]);

  const tools = replay("antigravity", 0, (events) => [
    events[0],
    { event: "step_update", step_update: { step_index: 1, state: "DONE", step_type: "tool", tool_name: "write_to_file", tool_info: { name: "write_to_file", parameters: { Path: "/tmp/worktrees/job1/a.js" }, output: "ok" } } },
    { event: "step_update", step_update: { step_index: 2, state: "DONE", step_type: "tool", tool_name: "run_command", tool_info: { name: "run_command", parameters: { CommandLine: "node --test" }, output: "Command exited with code 0.\npass 1" } } },
    { event: "step_update", step_update: { step_index: 3, state: "DONE", step_type: "tool", tool_name: "run_command", tool_info: { name: "run_command", parameters: { CommandLine: "false" }, output: "Command exited with code 1." } } },
    { event: "step_update", step_update: { step_index: 4, state: "DONE", step_type: "tool", tool_name: "edit_file", tool_info: { name: "edit_file", parameters: { Path: "/tmp/worktrees/job1/b.js" }, error: { type: "NOT_FOUND", message: "missing" } } } },
    events.at(-1),
  ]);
  assert.deepEqual(tools.summary.activity.files_written, ["a.js"]);
  assert.deepEqual(tools.summary.activity.commands.map((c) => [c.command, c.ok, c.exit_code]), [["node --test", true, 0], ["false", false, 1]]);
  assert.equal(tools.summary.activity.failed_calls, 2);

  const failed = replay("antigravity", 3, (events) => [events[0], { event: "result", result: { status: "ERROR", response: "", error: "RESOURCE_EXHAUSTED: Model quota limit reached" } }]);
  assert.equal(failed.summary.outcome, "failed");
  assert.equal(failed.summary.rate_limited, 1);
  assert.equal(replay("antigravity", 0, (events) => [events[0], { event: "result", result: { status: "CANCELED", response: "" } }]).summary.outcome, "cancelled");
  assert.match(replay("antigravity", 0, (events) => events.slice(0, 3)).summary.error, /without its result event/);
});

test("a plan task runs Antigravity CLI with Google OAuth check and skips an API-key sign-in", async () => {
  const { workspace, calls, agentEnvironment } = setUp({ candidates: [antigravity] });
  process.env.GEMINI_API_KEY = "AIza-must-not-reach";
  process.env.AGY_ADC_AUTH = "1";
  let job;
  try {
    job = await jobs.wait(jobs.start({ task: "first line?", workspace, client: "claude-code", allow_plan: true }).id, 20);
  } finally {
    delete process.env.GEMINI_API_KEY;
    delete process.env.AGY_ADC_AUTH;
  }
  assert.equal(job.status, "completed", job.error);
  assert.equal(job.summary.answer, "Plan delegation probe");
  const env = agentEnvironment();
  assert.equal(env.GEMINI_API_KEY, undefined);
  assert.equal(env.AGY_ADC_AUTH, undefined);
  assert.equal(calls().find((c) => c.tool === "release_capacity").arguments.requests, 2);

  const onKey = setUp({ candidates: [antigravity], sign_in: { antigravity: "apikey" } });
  const skipped = await jobs.wait(jobs.start({ task: "x", workspace: onKey.workspace, client: "claude-code", allow_plan: true }).id, 20);
  assert.equal(skipped.status, "failed");
  assert.match(skipped.skipped[0].reason, /\(Google OAuth\)/);
  assert.equal(onKey.agentStarted(), false);
});
