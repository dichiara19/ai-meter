---
name: delegate
description: Hand a self-contained coding task (reading and summarising code, finding usages, drafting tests, a small mechanical fix) to a coding agent on a local or free model, or, with the user's agreement, to Codex, Claude Code or Antigravity CLI on the user's other subscription plan, chosen with AI Meter, to save the coordinator's own quota. Use when the user asks to delegate, offload or run something on a free model or on their other plan, or when a well-specified side task does not need this conversation's context.
---

# Delegate a task to a free model with AI Meter

The `ai-meter-delegate` tools run a task with a coding agent already set up on this PC (Pi or OpenCode, or AI Meter's managed Pi), on a model served on this PC or a free one whose pool has room according to AI Meter, or, when the user agrees, with Codex, Claude Code or Antigravity CLI on one of the user's subscription plans (see *Subscription plans* below). You stay the coordinator: you write the task, check the answer and decide what to keep.

## When to delegate

Good fits:
- reading code and answering a precise question, or summarising files;
- finding where something is used or defined;
- drafting tests or documentation for code you name;
- a small mechanical change in files you name.

Keep it yourself when the task needs this conversation's context, a design decision, security-sensitive judgement, or secrets. Check the free model's answer as carefully as a stranger's: it may be shallower or wrong.

## What leaves this PC

The task, and every file the agent reads, go to the provider of the chosen model, except with a local model (`billing: "local"`), which runs on this PC. Providers of free models may log prompts or train on them. So the plugin never runs an agent in the user's folder itself:
- `read_only` works on a copy of the files Git tracks or would track, as they are on disk. Ignored files, symbolic links, submodules and files whose names suggest secrets (`.env` and its variants except `.env.example`, `.npmrc`, `*.pem`, `*.key`, private SSH keys) are left out; `secret_files_left_out` lists those it found. The copy is removed when the task ends.
- `modify` works in a new worktree made from the last commit, so ignored files such as `.env` are not in it. Committed files that look like secrets are, and `worktree.committed_secrets_visible` lists them: tell the user.
- The workspace must be in a Git repository.
- Neither is a sandbox: an agent can still read a path outside its folder. Never name such paths, or secrets, in a task.

## How

1. **Optionally look first.** `delegate_candidates` lists where a task can run now: candidates in AI Meter's order, each with its `context_tokens`, `max_output_tokens`, `efforts` and `why`, the reason for its place; each pool's room (and the warnings shared by all its candidates); `plans`, how much room every subscription plan has (see *Subscription plans* below); why other models are left out, and the agents found. `excluded` names the models only where you could act on the reason; otherwise it gives a count. Each candidate's `billing` says what it costs: `local`, `free`, `free_tier` or `included_in_plan`; one on a local model lists in `local.unverified` what nobody has confirmed, such as tool support. The order is a suggestion, not a rule: pin another allowed candidate when it suits the task better. Without `model`, the first candidate that starts is used. AI Meter puts first the models the user prefers, then pools with room, then the models that worked best on this PC (completed tasks minus failed and rate-limited ones, over 30 days), then models with a reply of at least 16k tokens, the largest models (unknown sizes first), the largest context and the fastest measured; for the same model, the agent with the smaller fixed cost per request (Pi about 4,600 tokens of system prompt per request, OpenCode about 9,600) and the one in the plugin's place. No catalogue states quality, so choose yourself when it matters, and pass `model` and `runtime`:
   - a model known to be good at code, with enough context for the files involved;
   - the user's preferred agent (`runtime`, and `where`) when they have one.
2. **Start it.** Call `delegate` with:
   - `task`: complete instructions. Name the files, say what to look for and the shape of the answer. The agent sees nothing else;
   - `workspace`: the absolute path of the repository root (the server may not run in it); it must be in a Git repository;
   - `mode`: `read_only` (default), or `modify` for a task that changes files;
   - optionally `model`, `runtime`, `where`, `managed`, `min_context`, `timeout_seconds`;
   - optionally `effort`, how long the model reasons: `low` for a lookup, `high` or more for a hard question. Only candidates that list it in `efforts` are used, so it can leave out the first ones; without it each agent keeps its own default;
   - `wait_seconds` up to 50, only when this turn needs the result;
   - `client_request_id`, a key of your own for this task: if the call fails or its answer is lost, call again with the same key and you get the job already started, not a second one. A new task needs a new key.
3. **Do not poll it.** A report of a job still running carries `next`, which says what to do, and `wait_command`. Follow `next`:
   - in Claude Code, run `wait_command` with Bash, `run_in_background: true` and the `timeout` that `next` gives. It ends when the job does and prints the report, which wakes you; meanwhile continue other work, or end your turn. If you end a turn with a report unread or a job unwatched, the plugin's Stop hook sends you back with the command to run;
   - in Codex, finish independent work, then call `delegate_wait` **before ending the turn** with all pending `job_ids` and the default 50 s wait. Read `ended` and follow `next` for any remaining ids, including on timeout. A background shell command cannot wake an idle Codex turn. If the tool is deferred, discover it by name. In Code Mode start the waiting cell with `// @exec: {"yield_time_ms": 60000}` on its own first line. If it yields, resume the same cell with `wait` and that yield time. Never start another wait for a live cell or write a loop;
   - in Antigravity CLI, run `wait_command` with `run_command` and `WaitMsBeforeAsync: 500` (do not poll `manage_task`). It ends when the job does and prints the report, which wakes you; meanwhile continue other work, or end your turn;
   - where that is not offered, call `delegate_wait` with the job ids once you have no other work left. It returns as soon as one ends, after at most 50 s.

   Never call `delegate_result` in a loop, and never sleep. Every answer of these tools lists in `ended_jobs` the jobs you started that ended and whose report you have not read: read each with `delegate_result`. `delegate_status` lists this session's recent jobs (`all: true` adds other sessions', which may hold another project's work: only when the user asks); `delegate_cancel` stops one, with the processes it started, and releases its lease. `timeout_seconds` covers the whole job, choosing the candidate included. At most four jobs run at once: a fifth is refused until one ends.
4. **Check the answer before using it.** `answer` is only the agent's own claim. A wrong but confident answer is common on small free models.
   - Check its claims against `activity`, which the plugin builds from the agent's tool events: `calls` (each tool call, its arguments in one line, and `failed`), `files_written`, and `commands` with `ok`, `exit_code` and `output_tail`, the end of the output. An answer that says tests pass needs a test command with `ok: true` and a passing result in its `output_tail`; one that says a file was changed needs that file in `files_written`. A claim with no matching call is unverified: say so, or check it yourself. No `activity` means the agent made no tool call.
   - Verify what matters against the code as well: `activity` shows that a command ran, not that it tested the right thing.
   - A failed call in `activity` is not a failed task: agents often try a command that does not match and go on.
   - `warnings` containing `agent_used_no_tools`: the agent opened no file. If the task needed the workspace, do not use the answer; delegate it again on another model.
   - `completed` means the agent ended normally; an answer cut off for length, or output the plugin could not read, is `failed` with the reason in `error`. On a completed task `error` is null; errors the agent recovered from, such as a rate limit it retried, are in `counters.recovered_errors` and need no action. Tokens are `null` when no event reported them, which is not zero.
5. **For `modify`, review the worktree.** The change is in `worktree.path`, on branch `worktree.branch`, made from the commit `worktree.base` (uncommitted changes in the user's checkout are not in it). `worktree.commits` lists commits the agent made, and `files` and `diff_stat` compare with the base, so they include them. New files are in the diff too, with status `A` (the plugin marks them intent-to-add, without staging content). Nothing is merged. Read the diff (`worktree.review`), then bring the change over yourself only if the user agrees, or discard it with `worktree.discard`.
6. **Tell the user** which agent and model ran it, what it drew on (`candidate.billing`), how long it took (`duration_seconds`), the requests and tokens from `counters`, and the room left: `plan.before` and `plan.after` for a plan, `room.before` and `room.after` for a free pool. When `room.before` is `null` the service reports no count: say the room is unknown, not that there is plenty.

## When it does not start

- `error` about `effort`: no matching candidate takes that level. Choose one it names, or leave `effort` out.
- `error` with `excluded`, `plans` and `runtimes`: no free model fits, or no agent has a key of its own. Explain the reasons, and when `error` names a plan that could take the task, ask the user. `runtimes.unsupported` lists agents that are installed but cannot be used (such as Gemini CLI, or Codex, Claude Code and Antigravity CLI on Windows), each with a `detail` sentence you can show. Never install an agent or handle a key: the user sets agents up.
- `next_step` (in the report, or in `delegate_candidates` when it finds no candidate): one sentence saying what the user can do in AI Meter's Settings so that a task can run, such as having AI Meter set up its copy of Pi, ticking a service's key for it, or starting WSL; or, after Cloudflare refused a task's token, adding the Workers AI permission to that token in Cloudflare's dashboard (the key in AI Meter is right, so do not send the user to AI Meter's Settings for it); or, after Cloudflare refused a model it keeps for its paid plan, choosing another model. Relay it to the user as it is; do not try to do it yourself.
- An `error` that ends with the agent's exit code and the start of its error output, such as "No API key found for openrouter.": the agent could not start the task. Show that line to the user; the fix is theirs.
- `skipped`: candidates that were tried and why, such as AI Meter's own error for that agent, an agent and place it has not verified, an agent in another WSL distribution, a key only exported in a WSL shell profile when the plugin runs on Windows, or a pool with no room.
- `excluded` with `agent_lists_price`: the service lists the model as free, but the agent's own list prices it, so the agent would pay for the first request before the plugin could stop it.
- AI Meter must be installed on Windows; its relay starts it when needed.

## AI Meter's managed Pi

A copy of Pi that AI Meter keeps for users with a key and no agent, inside WSL (`where: "wsl"`, with its `distro`) or on Windows (`where: "windows"`), each installed on its own. It exists only if the user installed it in AI Meter's Settings › MCP › Delegation agent and ticked there the services whose keys it may use; neither you nor the plugin can install it or give it a key. `runtimes.managed` lists each copy (installed, reachable, the services it holds a key for), and its candidates have `managed: true`.
- Never for a subscription plan, and after the user's own agents. When both copies are installed, the user's preference in Settings says which comes first; pin one with `where` only when the task needs it. `managed: true` pins the managed copies; `managed: false` keeps to the user's own agents.
- The copy inside WSL runs `modify` commands through Linux's `bash`. It works on repositories in WSL and on Windows folders; on a Windows folder, Git commands inside its working copy do not find the repository and Windows-only toolchains do not run: for such a project pin `where: "windows"`. From WSL, only the copy in your own distribution can be used.
- The Windows copy works on Windows folders only: a repository inside WSL (`\\wsl.localhost\...`, `\\wsl$\...`, however the path is written) skips it, with the reason in `skipped`. Its `modify` tasks run commands through Git Bash when AI Meter has bound the copy to Git for Windows, otherwise through PowerShell, never through WSL's `bash.exe`.
- `candidate.shell` says which shell ran the commands. It is known only when the task starts, so in a task for a managed copy say what to run ("run the tests") rather than shell command lines.
- It starts without variables that hold credentials or service addresses (API keys, tokens, passwords, base URLs, endpoints); everything else, `PATH` included, stays. Do not rely on such variables in a task for it.
- Its `grep` and `find` tools need ripgrep and fd on `PATH` (Pi downloads nothing while it works); without them they fail with an error.
- `warnings` containing `managed_key_redacted`: the agent output one of the copy's keys (in its answer, a commit, a file name...), and the plugin removed it everywhere in the report. The model and its provider still saw it: tell the user, and never ask the managed Pi to read its own configuration.
- `managed_key_check_failed`: the key file could not be checked after the agent ended (unreadable, or its keys changed more than once or were still being changed), so its answer, activity and changes are withheld (`error` says why). The worktree is still there: tell the user, and review it yourself only with their agreement.

## Best effort: only with the user's agreement

Some services, such as NVIDIA and the Gemini API, do not state prices or tool support. Their models are never ordinary candidates. They can be **best-effort candidates** when an agent's own model list has them at no price.

- `delegate_candidates` with `include_best_effort: true` lists them in `best_effort`. Each comes with `estimated`, which says what rests on the agent's word (`unverified`: price, tools, context, limits). Without the flag, `best_effort_available` counts them, and a failed job reports it too.
- **Before using one, ask the user.** Say that the information is estimated, and that the task may fail, stop or meet limits no one has stated. Then call `delegate` with `allow_best_effort: true`. Ordinary candidates are still tried first.
- If it fails, report the agent's error and decide with the user: try another model, or do the task yourself. Do not retry the same model on your own.

## Free tier: only with the user's agreement

Cloudflare Workers AI models are priced, but free within 10,000 Neurons a day. They are never candidates unless asked for: `excluded` reports them as `free_tier_not_allowed`.

- `delegate_candidates` with `include_free_tier: true` lists them, with `warnings: ["free_tier_budget"]`.
- **Before using one, ask the user.** Say that the task stops when it reaches what is left of today's free Neurons, and that on Cloudflare's paid plan the one request that crosses the limit is billed. Then call `delegate` with `allow_free_tier: true`.
- `agent_price_unknown` means no agent with a Cloudflare key prices the model, so its spending would be invisible; `allowance_unknown` that today's use could not be read. Neither can be worked around.

## Subscription plans: only with the user's agreement

The user's other plan can take a task too: from Claude Code, **Codex on the ChatGPT plan**; from Codex, **Claude Code on the Claude plan**; from Antigravity CLI, either (and Antigravity itself on the Google AI plan when enabled). Never the plan you run on: the plugin tells AI Meter which one that is (pass `coordinator` only if you are not Claude Code, Codex or Antigravity CLI on your own plan: the service you run on, or `other` if AI Meter does not read it). A plan task never draws on pay-as-you-go billing.

- **Their room is always shown.** `plans` in `delegate_candidates`, and in a job that found no candidate, gives each plan's windows (room left, the user's reserve, the reset), your own plan's included. `status` says whether a task could use it: `needs_agreement` means only the user's yes is missing, `unavailable` comes with the `reason`. When you tell the user where a task can run, say what room the plans have. When free candidates do not suit the task, propose a plan with `needs_agreement`, first one with `expiring: true`.
- They are never candidates unless asked for: `excluded` reports them as `plan_not_requested`. `delegate_candidates` with `include_plan: true` lists them, with `billing: "included_in_plan"` and the plan's `windows` (room left, the user's reserve, the reset).
- **Before using one, ask the user.** Say which plan and window the task would draw on and how much room is left above their reserve. Then call `delegate` with `allow_plan` naming the plan they agreed to: `openai`, `claude` or `antigravity`. Their yes is to that plan only: if it cannot take the task, the job fails and names the others with room; ask again before using one of those. Local and free models are still tried first; a plan whose room is about to be lost at a reset comes before other plans.
- `plan_off_in_settings`: the user has not turned the plan on in AI Meter's Settings › MCP › Subscription plans. Tell them; do not work around it.
- `plan_reserve` (with `until`): a window is at or below what the user keeps for themselves. `plan_extra_usage_on`: Claude's extra usage is on and would bill past the plan. `plan_credits_on`: Codex would spend credits past the plan. `plan_usage_unknown` or `plan_sign_in_not_confirmed`: AI Meter cannot see the plan's room or a plan sign-in. `plan_account_not_confirmed`: the account AI Meter read is not known to be the one the agent is signed in to (two accounts on Windows and in WSL, or one changed minutes ago). None of these can be worked around.
- A candidate skipped because its sign-in check failed is signed in with an API key, or not signed in, or its status command failed: the user signs in themselves. Never sign in or handle a credential.
- **Tell the user where the task drew from:** `plan.window`, the room `plan.before` and `plan.after` it. The room after includes anything else the account used meanwhile, and `plan.note` says when the reading is older than the end of the task.
- `warnings` containing `plan_overage_on_in_agent`: Antigravity CLI's own settings let the user's sessions pay past the plan with AI credits. Delegated tasks start with that off, so go on; mention it once.
- `counters.billed` means the agent showed billed usage (an API key, or extra usage) and the plugin stopped it: tell the user, and do not retry on that plan.
- Plan models are strong, but check their answer as you would any other.

## Money

- `counters.paid_request: true`: a request was priced above zero, so the plugin stopped the agent. That request was already made and is billed: tell the user, with `counters.cost`, and do not retry on the same model.
- On a free tier, `counters.allowance` is the budget in US dollars, and `paid_request: true` means the requests cost more than it: the free Neurons are used up for today. Tell the user, with `counters.cost`, and do not retry on that service today.
- `warnings` containing `openrouter_byok_fallback` (in `delegate_candidates`, on the OpenRouter pool): OpenRouter can retry a `:free` request on a provider key the user linked to OpenRouter (BYOK), billed to that account, while the agent still shows a price of zero. Mention it once. `counters.byok_fallback: true` means OpenRouter's error named such a key: tell the user that their linked key was used, and suggest unlinking it before delegating again.

## Good to know
- Copies of the task text and the agent's output are kept on this PC, in `~/.aimeter/jobs`. Folders of ended jobs are removed a week later, the next time a task starts; nothing removes them if no task starts again. The provider has its own copy (see "What leaves this PC").
