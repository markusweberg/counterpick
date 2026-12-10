# Migration: API keys → each player's own Claude account

Goal: nobody pastes an API key any more. Every player uses their own Claude plan (Pro, Max,
Team or Enterprise), and the API-key path is removed completely.

## The constraint that shapes everything

Counterpick **cannot sign players in to Claude itself**. Anthropic's Claude Code legal page
(<https://code.claude.com/docs/en/legal-and-compliance>, "Authentication and credential use")
does not permit third-party apps to offer Claude.ai login. It also forbids routing requests
through plan credentials on behalf of users, and forbids collecting, storing or passing along
Claude.ai credentials or session tokens. Sign-in must go through Anthropic's own flow.
The Agent SDK overview says the same thing.

The same page describes the pattern this plan relies on. Each end user signs in to the
**unmodified Claude Code binary** with their own plan, and nothing prevents that. Anthropic's
own docs also recommend running `claude -p --output-format json` as a subprocess for languages
other than Python and TypeScript. So the design is:

> Counterpick runs the player's own installed, logged-in `claude` CLI as a child process.
> It never sees, stores or passes along a credential. Login and plan limits are the player's
> business with Anthropic.

That is our reading of the docs, not an explicit ruling on this exact case. **Phase 0 gets
it confirmed in writing before anything ships.**

Rules that follow from it:
- Never use `claude setup-token`, `CLAUDE_CODE_OAUTH_TOKEN`, or read `~/.claude` credentials.
- Never bundle or patch the `claude` binary. The player installs it from Anthropic.
- Don't put "Claude" in the product name or use its logo. Plain text such as "uses your Claude
  Code login" is fine.
- Never pay for or pool usage on players' behalf.

## Phase 0 - go/no-go (before writing app code)

1. **Policy confirmation.** Write to Anthropic (<https://www.anthropic.com/contact-sales>, or
   the support contact on the legal page). Describe exactly this: a free, distributed Windows
   app that runs the user's own installed Claude Code with `-p`, about 2 calls per game, and
   never handles credentials. Ask whether it is permitted and which terms apply. The legal page
   points developers who "run Claude Code in your products" at the Commercial Terms. Read them.
   **No release until the answer is yes.**
2. **Latency spike on Windows.** This is the real technical risk. The shortlist has to land
   inside a 27-second pick timer, and every call now pays Claude Code's cold start. `--bare`
   would cut startup time but ignores subscription login, so we can't use it. Measure 20 runs
   each, with the real prompts, schema and flags below:
   - shortlist on `sonnet`, effort low
   - brief on `opus`, effort medium
   - a plain `claude -p "hi"` baseline

   Pass: shortlist p90 under about 15 s. If it fails, try keeping one process warm with
   `--input-format stream-json` and starting a new session per draft. If that fails too, the
   shortlist ships off by default (`ShortlistEnabled = false`) and only the brief stays.
3. **Pin down the CLI contract** on the current version:
   - `claude -p "hi" --output-format json | jq keys`
   - what `structured_output` looks like with `--json-schema`
   - what a logged-out run, an out-of-usage run and a bad schema each print
   - whether `claude auth status`, or something like it, exists and prints machine-readable
     output

   Record the findings in this file.

### Phase 0 findings (2026-12-10, Claude Code 2.1.289, Windows 11)

The spike script lives outside the repo. It pulls the real prompts and schemas out of
`ClaudeClient.cs` and runs them through `claude -p` with the flags from Phase 1.

**Auth check - settled.** `claude auth status` exists and prints JSON:
- signed in: `{ "loggedIn": true, "authMethod": "claude.ai", "subscriptionType": "pro", ... }`,
  exit 0
- signed out: `{ "loggedIn": false, "authMethod": "none", ... }`, exit 1

It also returns `email` and `orgName`. Counterpick must not read, show or log those. Use only
`loggedIn`, `authMethod`, `apiProvider` and `subscriptionType`. No probe call is needed, so
checking status costs the player nothing.

**Result JSON - settled.** `--output-format json` prints one object with these keys:
`type`, `subtype`, `is_error`, `result`, `structured_output` (only on success with
`--json-schema`), `stop_reason`, `terminal_reason`, `api_error_status`, `duration_ms`,
`duration_api_ms`, `num_turns`, `usage`, `modelUsage`, `total_cost_usd`, `session_id`,
`permission_denials`, and some others.

**Failure handling - settled, with surprises:**
- Auth failures report **`subtype: "success"` with `is_error: true`** and
  `terminal_reason: "api_error"`, exit code 1. The message is in `result`. Decide success or
  failure from `is_error`, `structured_output` and the exit code. **Never use `subtype`.**
- Signed out: `result` = "Not logged in · Please run /login", returned in about 1 s.
- An expired login that could not be refreshed: "Failed to authenticate: OAuth session
  expired and could not be refreshed". The UI treats this like signed out.
- **Concurrent token refresh:** "Failed to refresh OAuth token: another Claude Code process is
  refreshing it or exited mid-refresh. This is usually transient; retry in a minute". This can
  happen in normal play: the shortlist and brief overlap, or the player has Claude Code open
  elsewhere. Retry once after a short delay, then show the message.
- Invalid `--json-schema`: no JSON at all. Plain text on stderr
  ("Error: --json-schema is not valid JSON ..."), exit 1. Parse defensively.
- Process start overhead: a signed-out run took about 1.0 s wall time against 68 ms internal
  `duration_ms`, so a cold start of `claude.exe` costs about 1 s before any network.

**Environment - settled.** A shell started by the Claude desktop app inherits the app's own
`ANTHROPIC_*`/`CLAUDE_*` variables, and those can make `claude auth status` say "logged in"
when the standalone CLI is not. Counterpick strips all `ANTHROPIC_*` and `CLAUDE*` variables
except the provider-routing ones (`CLAUDE_CODE_USE_BEDROCK`, `CLAUDE_CODE_USE_VERTEX` and the
like), so the child sees the player's real CLI state.

**Timing - settled: GO.** These runs used a Pro plan, Claude Code 2.1.341, real prompts and
schemas, and a Top draft with a 6-champion pool and an 18-champion open pool.

| Call | Runs | Median | p90 | API time (median) | Process overhead |
|---|---|---|---|---|---|
| `claude -p "ok"` on haiku | 5 | 2.4 s | 2.8 s | 0.9 s | 1.6 s |
| Shortlist, sonnet, effort low | 8 | **10.9 s** | **11.1 s** | 9.5 s | 1.4 s |
| Shortlist, haiku, effort low | 5 | 18.3 s | 22.8 s | 17.1 s | 1.3 s |
| Brief, opus, effort medium | 4 | **31.8 s** | 32.4 s | 30.6 s | 1.2 s |

- The shortlist on Sonnet passes the 15 s gate with plenty of room inside the 27 s pick
  timer, and it was very consistent (10.3 to 11.2 s). **Draft tips stay on by default.** No
  warm-process trick is needed.
- The brief runs about 3 to 6 s slower than the API path. Today's trace log shows 25.8 s and
  29.4 s on `claude-opus-5-5` over the API. It is read on the loading screen, so that's
  acceptable.
- Haiku was **not** faster: 6 s twice, then 17 to 22 s. Don't offer it as the "fast" choice.
- Every schema call takes **2 turns** (`num_turns: 2`, `stop_reason: "tool_use"`), because
  Claude Code delivers structured output through a tool turn. That accounts for part of the
  slowdown, and there's nothing to tune.
- Estimated `total_cost_usd` per call: about $0.03 for a shortlist. This counts against plan
  limits, not a bill.

**Other results - settled:**
- `structured_output` holds the parsed object, matching the schema exactly (`recommendations`
  and `openPicks`). `result` holds the same JSON as a string. Read `structured_output`.
- The `opus` alias resolved to `claude-opus-5-5`, `sonnet` to `claude-sonnet-5-5` and `haiku`
  to `claude-haiku-5-5`. These are the same ids the Models API lookup chose, so dropping the
  lookup loses nothing. `modelUsage` reports the resolved id for the trace log.
- Pinned `claude-haiku-4-5` with `--effort low` **works**: the CLI handles it. Remove the
  Haiku 4.5 special case.
- A signed-out run reports `api_error: "no_credential"`. Use that field rather than matching
  the English text. Newer CLI versions also add `credential_expires_at`, `ttft_ms` and
  `time_to_request_ms`.

**Which sign-ins to accept.** `claude /login` also offers a Console (API) account, and Claude
Code started from inside the Claude desktop app inherits the app's connection. Counterpick
treats Claude Code as ready only when `authMethod` is `claude.ai`, or when `apiProvider` is a
cloud provider (Bedrock, Vertex, Foundry) for enterprise setups. For anything else it says
"Claude Code is signed in with an API account. Run `/login` and choose your Claude account."

**Still open:**
- What a plan usage-limit error looks like. It can't be forced on demand. Phase 1 handles it
  generically: `is_error` plus the `result` text shown to the player. Capture the real output
  the first time it happens and add a specific message then.
- The policy confirmation from Anthropic (step 1). Only you can request it.

## Status

- **Phases 1 and 2: done** (2026-12-10, not yet released). Live check through the real
  client code on a Pro plan: shortlist in 8.6 s and brief in 29.5 s, both parsed. A
  cancelled call leaves no `claude.exe` running. Data tests cover the output shapes in
  `ClaudeCodeOutput.cs`.
- **Phase 3: docs done** (README, REMAINING-WORK). The one-time "your old key was
  removed" note is in Settings. **Not released:** 1.1.0 waits for Anthropic's policy
  confirmation, and the README tells people not to share it until then.

## Phase 1 - new client (`src/Counterpick.App/Services/ClaudeClient.cs`)

Keep the public surface: `ShortlistAsync`, `BriefAsync`, the prompts, the schemas, `Clean`
and `NormaliseVerdict`. Replace only `Complete`, `Client`, and the model lookup.

**The call.** Each `Complete` starts one process:

```
claude -p
  --output-format json
  --json-schema <ShortlistSchema | BriefSchema>
  --model <alias or pinned id>
  --effort <low | medium>
  --system-prompt-file <%LOCALAPPDATA%\Counterpick\claude\shortlist.md | brief.md>
  --tools ""
  --no-session-persistence
  --setting-sources user
```

- The user turn (the draft JSON) goes in on **stdin**, not argv. That avoids Windows
  command-line length limits and keeps draft data out of process listings. Pass the schema
  through a temp file if `--json-schema` accepts a path. Otherwise pass it as an argument,
  since it is small and constant.
- **Working directory:** an empty folder that Counterpick owns
  (`%LOCALAPPDATA%\Counterpick\claude\cwd`). Without `--bare`, `-p` runs project hooks and
  `.mcp.json` servers from the cwd even in untrusted folders. It must never be the player's
  Documents folder.
- **Environment:** copy the parent environment and remove `ANTHROPIC_API_KEY`. In `-p` mode
  that key always wins over the subscription login, and the whole point is that it doesn't
  apply. Keep `CLAUDE_CODE_USE_BEDROCK`, `CLAUDE_CODE_USE_VERTEX`, proxy variables and
  similar. Enterprise players whose admin routes Claude Code through a cloud provider or a
  gateway then just work.
- **Result:** parse stdout JSON. Treat the call as failed when `is_error` is true, when
  `structured_output` is missing, or when the exit code is non-zero. Map the `subtype` and the
  message into the existing `InvalidOperationException` messages the UI already shows. Add
  three new ones:
  - "Claude Code isn't installed"
  - "Claude Code isn't signed in - open a terminal and run `claude`"
  - "You've hit your Claude plan's usage limit - it resets at …"
- **Cancellation and timeout:** kill the whole process tree on `ct` and after a hard timeout
  (shortlist 25 s, brief 90 s). Today a cancelled HTTP call just drops; a leaked `claude.exe`
  would not.
- **Tracing:** log the model, duration, `usage`, and `total_cost_usd`. That cost is an
  estimate only, not billing, but it is useful for comparing with the old roughly 10 cents a
  game.

**Models.** Delete `LatestModelsAsync`, `ForgetModels`, `Fallback` and the Models API call.
Claude Code's own aliases (`opus`, `sonnet`, `haiku`, `fable`) already resolve to the newest
model the player's plan allows. Pass the family setting through as `--model`. A pinned full id
still passes through unchanged. Settings no longer shows "newest model = X" from the API.
Either drop that line or show the model id the last call reported.

**Lost from the API path, and accepted:**
- Explicit `cache_control` on the system prompt. Claude Code manages caching itself.
- The Haiku 4.5 effort special case. Phase 0 showed the CLI accepts `--effort` there, so the
  guard goes.

**Finding `claude.exe`.** Check, in order:
1. A `ClaudePath` override in config. This also lets tests point at a fake executable.
2. `PATH`.
3. `%USERPROFILE%\.local\bin\claude.exe` (native installer).
4. The npm global `claude.cmd`.

Cache the path for the run. Add a `ClaudeStatusAsync()` that returns `{ installed, version,
signedIn }`, based on `claude --version` and `claude auth status` (JSON, no model call, so it's free). Run
it in the same stripped environment as real calls. Read only `loggedIn`, `authMethod`,
`apiProvider` and `subscriptionType`, and apply the "which sign-ins to accept" rule from
Phase 0.

## Phase 2 - remove the key path

- `src/Counterpick.App/Services/AppConfig.cs`: delete `ApiKey`, `ApiKeyProtected`,
  `KeyUnreadable`, `LegacyApiKey`, `WorkspaceId`, `Entropy`, and `Protect`/`Unprotect`. Add
  `ClaudePath` (optional). **Scrub on load:** if the old file still has an `ApiKeyProtected`,
  `ApiKey` or `WorkspaceId` property, rewrite config.json without them. A dead encrypted key
  should not sit on disk forever.
- `src/Counterpick.App/Counterpick.App.csproj`: remove the `Anthropic` package reference.
- `src/Counterpick.App/Services/Bridge.cs`: remove `config.setApiKey` and the `workspaceId`
  branch of `config.set`. `config.get` returns `claude: { installed, version, signedIn }` in
  place of `hasApiKey`, `keyUnreadable`, `workspaceId` and `latestModels`. Add
  `claude.check`, which re-runs the status check.
- `src/Counterpick.Web/src/types.ts`, `session.ts`: `scoringBlocker()` returns `"claude"` in
  place of `"key"` when Claude Code is not installed or not signed in.
- `src/Counterpick.Web/src/ui/settings.ts`: replace the "Anthropic API key" and workspace
  panel with a "Claude" panel:
  - status pill: Ready / Not signed in / Not installed
  - version
  - for each state, the one next step: an install link to Claude Code's docs, or "open a
    terminal, run `claude`, sign in", plus a Check again button
  - a line saying usage counts against the player's own Claude plan

  Change the page subnote so it no longer says "Nothing is sent anywhere but the API".
- `src/Counterpick.Web/src/ui/views.ts`: the "Add your Anthropic API key" notice becomes the
  same three-state Claude notice. `main.ts`: drop `apiKeyForm` and `key-clear`.

## Phase 3 - docs and release

- `README.md`, "Sharing it": rewrite for the new setup.
  - Each player needs a Claude plan and Claude Code installed and signed in once. Point to
    Anthropic's install docs; don't copy them.
  - Usage counts against their plan's limits. There is no per-game bill.
  - Delete the API-key safety bullets and the "pay for everyone via a backend" paragraph,
    which no longer applies.
  - Keep the trace-log note, and add that the log holds no Claude credentials either.
- `docs/REMAINING-WORK.md`: replace the bring-your-own-key item.
- Release as **1.1.0**. On first launch after the update, if a key was scrubbed, show a
  one-time notice: "Counterpick no longer uses your API key. It now uses your Claude Code
  login. You can delete the key at console.anthropic.com."

## Testing

- A fake `claude` executable (a small console project or script), selected through
  `ClaudePath`, that replays canned JSON: success, `is_error`, missing `structured_output`,
  not signed in, usage limit, hang (for the timeout and kill test), non-zero exit.
- Real runs on a Pro account and on a Team/Enterprise account. Use a Bedrock/Vertex-routed
  setup too, if one is available.
- One full live draft per account type, timing the shortlist against the pick timer.

## Order of work

Phase 0 decides whether this ships at all and in what shape (shortlist on or off by default).
Phases 1 and 2 land together in one change, because a build with neither path working is not
releasable. Phase 3 goes with the release.
