I've mapped how T3 Code (at `5d686d07`) wires its MCP server and delegated children into Claude Code, Codex and Antigravity. The short answer: T3 starts every agent session itself and hands that session a private credential for its own MCP server. Each child is a separate T3 thread with its own session and credential. When a child finishes or asks a question, T3 pushes a new message into the parent's conversation. A server added with `claude mcp add` (or the other CLIs' equivalents) cannot push messages into a session, so it has to rely on each CLI's own wake features.

Paths are relative to `/home/giuse/Project/_ref/t3code`. **[read]** means I saw it in the code; **[inferred]** means my own reasoning.

## Shared parts (all three providers)

**MCP server.** One HTTP MCP endpoint at `/mcp`, stateless, speaking protocol versions 2025-06-18 and 2026-07-28 (`apps/server/src/mcp/McpHttpServer.ts:208-209, 1730-1738`). **[read]**
- It refuses any request that carries a browser `Origin` header (`:499`).
- It answers an empty 200 as 202 (`:196-206`).
- It accepts and drops undefined notifications because the Go MCP SDK sends one and closes its connection on a 400 (`:211-238`).

**Per-session credential.** `McpSessionRegistry.issue` (`McpSessionRegistry.ts:127-171`) creates one credential per thread and provider session. **[read]**
- It is 32 random bytes in base64url, stored only as a SHA-256 hash, and handed to the session as `Authorization: Bearer <token>`.
- The endpoint is `http://127.0.0.1:<port>/mcp` (`:118-120`).
- The token stops working after 24 hours idle (`:74`); a new provider turn refreshes it (`touch`).
- The token resolves to `{threadId, providerSessionId, providerInstanceId, subagent, capabilities}`. That binding is how a tool knows which thread called it.
- The token is created and stored in `ProviderSessionManager.ts:943-967`, together with a `hasPendingWake` check.
- A provider token gets no OAuth challenge (`McpHttpServer.ts:140-171, 243`). OAuth is only for outside clients.

**Tools reserved for T3's own sessions.** `delegate_task`, `task_status`, `task_cancel` and `request_secret` are marked `hiddenFromOutsideClients` (`toolkits/orchestrator/tools.ts:94-134, 216-229`; `McpInvocationContext.ts:229-233`). A client added with `claude mcp add` never sees them, and the user docs say the same (`docs/user/outside-agents.md:38`). **[read]**

**Deferred tool listing.** **[read]**
- A client that sends the `t3-tool-exposure: deferred` header sees only `orchestrator_capabilities`, `delegate_task`, `task_status` and `tool_search`. `tool_search` adds matching tools to that session's list and sends `tools/list_changed`.
- `deferred-proxy` sees a fixed core set plus `tool_call`, a generic "invoke tool X by name" tool. `tool_search` returns schemas capped at 8 KB (`McpToolExposure.ts:9-20, 93-157`; `McpHttpServer.ts:1821-1975`).

**`delegate_task` semantics** (`OrchestratorMcpService.ts:3358-3558`; schema in `packages/contracts/src/orchestratorMcp.ts:194-225`). **[read]**
- It requires an active run owned by the caller's provider session; otherwise it fails with `parent_not_active` (`:3368-3380`).
- The child's runtime mode is the parent's or narrower. A wider one is refused; an inherited mode the target provider lacks steps down (`delegatedTaskModes.ts:40-76`).
- `isolation:"worktree"` resolves the parent's HEAD commit and creates a prepared checkout (`:3428-3487`).
- `mode:"wait"` blocks for at most 45 s (`threadAccess.ts:390-391`). `mode:"async"` (the default) returns at once with `next: "Completion wakes this thread. Do not wait on it or poll it…"` (`orchestratorMcp.ts:261-262`).
- `completionWake` is `"always"` for async and `"settled_only"` for wait (`:3514`).

**How the parent is woken.** **[read]**
- When the child finishes, the orchestrator builds a wake message: `Delegated task "<title>" [status] in child thread … :\n<result>`, with results inlined up to 16 KB, otherwise "Use task_status…" (`Orchestrator.ts:1152-1181`).
- If the parent has a running turn and its provider supports steering, the message is sent as `steer_active` into that turn. Otherwise it is queued and becomes a new turn when the parent is idle (`Orchestrator.ts:9241-9294`). It never interrupts a turn.
- A child's question is sent to the parent as a `message.dispatch` with `queue_after_active` and text that says to use `t3_pending_request` (`DelegatedTaskQuestionReactor.ts:35-60`).
- So in every case the parent learns by T3 injecting a user-role turn. Each provider's injection method is described below.

## 1. Claude Code

**How it is driven.** **[read]**
- Through `@anthropic-ai/claude-agent-sdk` `^0.3.321` (`apps/server/package.json:37`). `query()` gets a streaming input queue (`ClaudeAdapter.ts:1781-1787, 1942-1950`), with `systemPrompt: {preset:"claude_code", append: …}`, `includePartialMessages` and `settings` passed as flag settings (`:2828-2929`).
- Version policy: Claude Code `>=2.1.280` supported, `>=2.1.301` recommended, below 2.1.111 unsupported (`model-manifest.json:25-33`).

**How the MCP server is attached.** **[read]**
- `claudeMcpQueryOverrides` (`:3016-3050`) builds `mcpServers["t3-code"] = {type:"http", url, headers:{Authorization}, timeout: 65 min}`. The default 60 s timeout is too short because `request_secret` can wait an hour (`:3010-3011`).
- The servers are sent over stdin with `queryRuntime.setMcpServers()` after `initializationResult()`, never on the command line, to keep the credential out of argv and inherited environments (`:1788-1789, 1956-1999`).
- Timeouts: 5 minutes for boot and 90 s for MCP registration (`:475-476`). On a registration timeout T3 reopens with only `t3-code` and marks the user's servers unavailable (`:2397-2429`).
- On resume it sets `MCP_CONNECTION_NONBLOCKING=0`, otherwise the first request goes out before MCP connects and Claude reports the server as disconnected (`:2537-2562`).

**Headless permissions.** **[read]**
- `allowedTools` gets `mcp__t3-code__*`, or in a read-only sandbox an explicit list of read-only tools (`:2981-3005, 3030-3036`). The user's own servers are deliberately not pre-approved.
- Runtime mode maps to Claude's permission mode as follows (`:4029-4137`). `bypassPermissions` also sets `allowDangerouslySkipPermissions`.

| T3 runtime mode | Claude permission mode |
|---|---|
| full-access | `bypassPermissions` |
| auto | `auto` |
| auto-accept-edits | `acceptEdits` |
| approval-required | `default` |
| plan interaction mode | `plan` |

- `canUseTool` is always installed.
- When a T3 tool needs the user's approval, it is an MCP elicitation from server `t3-code`, matched against `McpProviderSessions.findApprovalRequest` (`:15089-15106`).

**Deferred tool loading.** **[read]**
- Claude Code hides MCP tools behind ToolSearch. T3 marks `t3_background_wait` and `request_secret` with `_meta {"anthropic/alwaysLoad": true}` (`tools.ts:175, 228`).
- It forces `ENABLE_TOOL_SEARCH=true` when the user's `auto:N` setting would send every schema (`:2565-2576, 2815-2817`).
- The prompt says "T3 tools may load late. Try the name once" (`orchestrationInstructions.ts:54`), and the device instructions name the `select:mcp__t3-code__…` query to load them (`:89-92`).
- Native subagents get T3's instructions through a `SubagentStart` hook that returns `additionalContext` (`:2900-2919`).

**Child launch.** **[read]** Each Claude child is its own SDK session (`:2537-2540`) with its own credential (`subagent=true`), model selection and runtime policy. Effort is passed as `effort` (`:2840-2844`).

**Message injection.** **[read]**
- Steer into a running turn: an `SDKUserMessage` with `priority:"next"` on the input queue. `"now"` would interrupt a reply or tool. Prompts starting with a slash are held by Claude for a separate turn, so path-like ones are sent with `client_composed` (`:16919-16936`).
- Idle: a new user message on the same queue, or a reopen with `resume`.
- When Claude's own background tasks report after the turn ended, T3 opens continuation runs (`ProviderContinuationRequests`).
- A `Stop` hook returns `{continue:false}` while a T3 wake is pending, so Claude's goal loop does not keep re-prompting (`:15553-15569`).

## 2. Codex CLI

**How it is driven.** **[read]**
- `codex app-server -c thread_unload_delay_secs=0 <launchArgs>` (`codexLaunchArgs.ts:19-28`), spoken over JSON-RPC by `packages/effect-codex-app-server`.
- `initialize` declares `experimentalApi:true` and opts out of `turn/diff/updated` (`CodexAdapter.ts:403-411`). Version is parsed from `codex-cli X.Y.Z` (`CodexProvider.ts:151-155`).
- Version policy: `>=0.156.0` supported, `>=0.159.0` recommended, below 0.149 broken (`model-manifest.json:4-13`).
- One app-server serves many threads, so per-thread settings travel as config overrides (`:1926`). **[read]**

**How the MCP server is attached** (`codexThreadRuntimeParams`, `:1866-1973`, sent in `thread/start`/`thread/resume` `config`). **[read]**
- `mcp_servers.t3-code = {url, tool_timeout_sec: 3900, http_headers:{Authorization}, disabled_tools:["t3_thread_wait","delegate_task"]}`.
- A second registration, `mcp_servers.t3-code-direct`, uses the same URL plus header `t3-direct-tools: 1`, with `enabled_tools` set to those two tools and `omit_tools_from:["code_mode","deferred"]`. The reason: Code Mode runs a blocking wait as a nested call and the model keeps polling it (`:1813-1824, 1901-1911`). The server lists only that pair for the header (`McpHttpServer.ts:1960-1966`).
- Overrides are per name (dotted keys), so the user's `config.toml` servers survive. Server names containing a dot are skipped because Codex splits keys on every dot (`:1853-1855`).
- `mcp_optional_startup_grace_ms: 10000`, because the default 1 s excludes cold `npx`/`uvx` servers (`:1787-1794`).

**Headless permissions.** **[read]**
- Runtime mode maps to Codex settings (`:831-906`):

| T3 runtime mode | Approval policy | Sandbox |
|---|---|---|
| approval-required | `untrusted` | readOnly |
| auto-accept-edits | `on-request` | workspaceWrite |
| auto | `on-request`, reviewer `auto_review` | workspaceWrite |
| full-access | granular: `mcp_elicitations:true`, others off | dangerFullAccess |

  For full-access, the plain `never` policy also rejects browser and app prompts before the client sees them.
- MCP tool approvals arrive as `mcpServer/elicitation/request`. In full access they are accepted unless the request is one of T3's own.
- Otherwise T3 offers "Always allow in this project", stored per project, provider instance, server and tool, and re-checked on every call (`:7391-7523`; `permission-modes.md:16-20`).

**Child launch.** **[read]**
- `thread/start` with `threadSource:"subagent"` for delegated children (`:9857-9872`).
- `turn/start` carries `model`, `effort` (the explicit option, else the descriptor's current value, else an override — the comment says `config.toml` may name an effort the model rejects), `summary`, `approvalPolicy`, `sandboxPolicy` (extra roots become `writableRoots`), `serviceTier`, `collaborationMode`, and `cyberAccessProgram` on every turn (Codex keeps no per-thread value) (`:977-1077`, cyber access at `:931-941, 1007-1014, 1066`).
- T3's instructions go in `additionalContext` (`:1022-1049`). Entries over 4 KB are truncated by Codex (`orchestrationInstructions.ts:20`).

**Message injection.** **[read]**
- Running turn: `turn/steer {clientUserMessageId, expectedTurnId, input}`. It takes no `additionalContext`, so unsent notes are wrapped as `<external_*>` text (`:10194-10240`).
- Idle: `turn/start`. Server-originated wakes are tagged as trigger `"automation"` (`:958-975`).

## 3. Antigravity (`agy`)

**How it is driven.** **[read]**
- Over ACP: `agy acp --gemini-dir <T3 profile> --app-data-dir antigravity-acp [--log-file …]`, with `extendEnv:false`. T3 uses its own Gemini profile, separate from the user's terminal sign-in (`antigravityAuthSupport.ts:763-790`).
- Generic ACP runtime with `resumeMethod:"resume"`, `cancelBehavior:"wait-for-prompt"`, `clientInfo` `t3-code` (`AntigravityAcpSupport.ts:141-218`).
- Version policy: `>=1.5.1 <2` supported, `>=1.5.22` recommended, below 1.5.1 broken (`model-manifest.json:79-89`). 1.5.1 is also the first release that serves non-allowlisted editors (`AntigravityConfig.ts:27`).

**How the MCP server is attached.** **[read]**
- The flavour sets `mcpOverHttp:true` and `deferMcpTools:"proxy"` because "Antigravity freezes its toolbox per turn" (`AntigravityAdapter.ts:407-410`).
- `acpMcpContext` (`packages/provider-acp/src/server/adapter.ts:1304-1385`) prepares three lists; the runtime picks one from the agent's advertised capabilities (`AcpSessionRuntime.ts:2342-2360`).
- agy 1.5.22 advertises no `mcpCapabilities` (`AntigravityAcpSupport.ts:173`). So `t3-code` reaches agy as a **stdio** entry: T3 re-invokes itself with `acp-mcp-bridge` and env `T3_ACP_MCP_ENDPOINT`, `T3_ACP_MCP_AUTHORIZATION` and `T3_ACP_MCP_TOOL_EXPOSURE=deferred-proxy`, and the bridge relays stdio to the HTTP endpoint (`AcpMcpStdioBridge.ts`). The HTTP form with headers is used only when agy advertises http.
- Session `_meta.antigravity.eagerMcpServers:["t3-code"]` from agy 1.5.26. Without it agy loads client servers lazily through `call_mcp_tool` (`AntigravityAcpSupport.ts:89-128`; `AntigravityAdapter.ts:222`).
- Servers that the profile's `mcp_config.json` already loads are filtered out of the session list, because agy keeps a session copy named `<name>_<hash>` (`:85-86, 148-164`).
- Before the first prompt, T3 polls agy's language server (`GetMcpServerStates`) for up to 10 s until the profile's MCP servers settle (`:737-779`).
- The prompt also tells the agent how to call T3 tools from the terminal (`acp-mcp-call`) if the injected server's tools never appear (`orchestrationInstructions.ts:94-99`).

**Permissions.** **[read]**
- Session modes map as full-access `yolo`, auto-accept-edits `auto_edit`, auto `auto`, approval-required `default` (`:220-231`).
- A comment there says the agy CLI rejects `yolo`/`auto_edit` and sessions without native Auto reject `auto`. Those sessions stay in `default`, and T3 answers each `session/request_permission` from the live policy.
- T3 recognises its own tool calls by title (`Run mcp_t3-code_<tool>` or `MCP Tool <tool>` with `ServerName:"t3-code"`) and auto-allows them in Auto and Auto-accept edits (`:238-293`).
- The docs warn agy may still send native approval prompts in Full access (`permission-modes.md:42`).

**Message injection.** **[read]**
- agy 1.5.0 and later treat a second `session/prompt` during a running turn as a steer (`steersWithPrompt`, `:89-98`; ACP adapter `adapter.ts:745-761`). Earlier versions queue it.
- Idle: a new `session/prompt`.
- agy wakes itself when a background command or timer finishes, streaming with no prompt open. T3 handles that with `enablePostSettleContinuation` and `wakeOnDetachedRequest`, plus a 30-minute hold in case agy loses that wake (`AntigravityAdapter.ts:431-444`).
- Instructions travel inside the prompt (`<t3_code_instructions>…<user_request>`), because ACP has no system field (`orchestrationInstructions.ts:117-149`).

**Quirks.** **[read]**
- agy adds a display-only `toolSummary` argument to every MCP call, and models copy it into proxied arguments. T3 strips it when undeclared (`McpHttpServer.ts:1800-1815`).
- Inline MCP results are capped around 10 KB (`McpToolExposure.ts:19-20`), and long HTML arguments are cut to a marked 8,000-character tail (`McpProviderSessions.ts:32-34`).
- A prompt can sit open with no updates, so T3 uses a 15-minute inactivity timeout (`:498-499`).
- agy auto-resumes interrupted sessions before MCP attaches (`:427-429`).
- Stop recycles the agy process (`:449`).

## Windows and WSL notes **[read]**
- On Windows the ACP terminal fallback (`acp-mcp-call`) runs through a generated `.cmd` launcher (`adapter.ts:1218-1249`).
- Claude in Chrome is unavailable under WSL (`providers-claude.md:56`).
- agy's login is started without `DISPLAY`/`WAYLAND_DISPLAY`, so it prints the sign-in link instead of opening a browser (`AntigravityDriver.ts:889-890`).

## 6. What a standalone MCP server can and cannot replicate

**Cannot replicate** **[inferred]**
- Injecting a turn or steer. That needs the SDK input stream, `turn/steer`/`turn/start`, or a second `session/prompt` — all held by whoever started the session.
- Per-session tokens tied to the caller's thread. T3 relies on that binding for `parent_not_active` and mode limits.
- Setting `eagerMcpServers` for agy, which only the ACP client can do.
- Answering approval prompts on the CLI's behalf.

**Can replicate**
- Static configuration of the same server:
  - Claude: `--transport http` with an `Authorization` header and an `allowedTools` rule `mcp__<name>__*` for headless runs **[inferred]**.
  - Codex: `url`, `tool_timeout_sec`, `http_headers` or `bearer_token_env_var`, `enabled_tools`/`disabled_tools`, `omit_tools_from` — T3 reads these same keys (`AgentMcpServers.ts:165-175, 222-237`) **[read]**.
  - agy: the profile's `mcp_config.json` **[read]**.
- Tool-design lessons **[read]**:
  - Keep blocking waits at or under 45 s and return a `next` hint.
  - Put `anthropic/alwaysLoad` on the few tools Claude must always see.
  - Register a direct-only copy of wait tools for Codex Code Mode.
  - Accept a stray `toolSummary` for agy.
  - Keep results under about 8 KB for agy.
  - Offer a `tool_search` + `tool_call` proxy for toolboxes frozen per turn.
- Long timeouts are configuration, not protocol: Claude defaults to 60 s (`ClaudeAdapter.ts:3010`), and T3 uses 65 minutes for both Claude and Codex **[read]**.
- Approvals your server needs from the user can use MCP elicitation; both Claude and Codex present elicitations from servers **[read]**.

**Native features that could stand in for the wake**
- **Claude Code** **[read]**:
  - Background Bash, Monitor and background `Agent` results come back as `task_notification`, and Claude wakes the session for them (`ClaudeAdapter.ts:4819-4848`).
  - A background `sleep` is a timer Claude wakes the agent for (`:2604-2611`). `ScheduleWakeup` exists (`:4514`).
  - A standalone server could have the agent run a blocking "wait for task X" CLI in background Bash **[inferred]**.
  - Hooks such as `Stop` and `SubagentStart` exist, and T3 uses them, but they can only steer the turn that is ending.
- **Codex**:
  - The app-server has `hooks/list` and `hook/started`/`hook/completed`, plus a `codex_hooks` feature flag (`_generated/meta.gen.ts:37,153-155`; `codexLaunchArgs.ts:77`) **[read]**.
  - I found **no evidence** of a `notify` hook or any way for an outside process to resume a TUI turn.
- **agy**: it wakes after a background command or timer finishes (`AntigravityAdapter.ts:431-433`) **[read]**. A long-running shell wait is therefore the likely substitute **[inferred]**.