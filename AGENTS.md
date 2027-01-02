# AGENTS.md

> **Native Windows work:** [Use WinApp CLI first](#use-winapp-cli-proactively).

## Working agreement

These instructions govern coding agents, not end-user Gateway workspace `AGENTS.md` templates.
Use [agent readiness and workflow checks](docs/AGENT_WORKFLOWS.md) when changing them.

- Keep read-only requests read-only. Implementation does not authorize commits, pushes, publication, GitHub metadata changes or shared runtime changes. A successful tool exit alone does not prove the intended work ran.
- Preserve unrelated work in the current task-owned worktree. Delegate independent work only when separate context helps. Set a bounded goal and evidence requirement; keep one writer per worktree.
- Investigate failures, fix causes and validate repairs. Track CI failures and unresolved issues in session tools only, never checked-in backlogs. Report blockers directly. Recording or deleting a failure does not resolve it.

Start with the reported behavior, production owner and existing tests. Use the matching routes below and [owner guides](#architecture-context-for-new-agents).

**Networking, IPC and cross-process handoffs:** Before generating, changing or reviewing behavior, follow [network-handoff](.agents/skills/network-handoff/SKILL.md), then the affected owner's guide. This includes retries, deadlines, reconnect, configuration apply, process launch, cancellation and cleanup, not just setup or failure cases. Trace the producer contract and installed-version support before adding consumer behavior. Propose missing guarantees upstream with evidence; do not work around them locally.

| Task | Entry point |
|---|---|
| Write, review, or restructure documentation/instructions | [Docs instructions](docs/AGENTS.md) and [technical-documentation](.agents/skills/technical-documentation/SKILL.md) |
| Write or review a regression test | [Test authoring](docs/TEST_COVERAGE.md#writing-a-regression-test) and [test-audit](.agents/skills/test-audit/SKILL.md) |
| Select tests and required proof | [Windows testing](.agents/skills/openclaw-testing/SKILL.md); use the [proof skill](.agents/skills/openclaw-proof-validation/SKILL.md) for runtime evidence |
| Simplify your own completed change before PR preparation | [PR simplification](.agents/skills/pr-simplify/SKILL.md); preserve distinct Windows contracts and reprove the reduced diff |
| Prepare a local PR body and readiness handoff | [Windows PR preparation](.agents/skills/windows-pr-prepare/SKILL.md); publication needs separate authority |
| Retrigger CI on a PR with failing checks | [retrigger-flaky-ci](.agents/skills/retrigger-flaky-ci/SKILL.md); rerun only failures unrelated to the PR's changes, otherwise warn |
| Change a WinUI owner or its caller | [WinUI instructions](src/OpenClaw.Tray.WinUI/AGENTS.md) and the affected architecture ledger rows |
| Debug Companion, setup, Gateway connection, node capabilities, packaging, or `system.run` | [Windows debugging](.agents/skills/openclaw-debugging/SKILL.md) |
| Native diagnostics, API discovery or Sandbox runs | [WinApp and Sandbox selection](#use-winapp-cli-proactively) |
| Drive the app through local MCP | [windows-app-mcp](.agents/skills/windows-app-mcp/SKILL.md); use [winnode](.agents/skills/winnode/SKILL.md) for the shipped command contract |
| Review code | [Shared autoreview](.agents/skills/autoreview/SKILL.md); use [Hanselman review](.agents/skills/hanselman-code-review/SKILL.md) when adversarial review is requested |
| Run remote native Windows proof | [Crabbox](.agents/skills/crabbox/SKILL.md), with explicit host/provider authority |
| Test against a source-built native Gateway | [native-gateway-from-source](.agents/skills/native-gateway-from-source/SKILL.md) |
| Uninstall or clean for a retest | [uninstall](.agents/skills/uninstall/SKILL.md), with target inventory and destructive confirmation |
| Audit the whole issue/PR landscape | [global-repo-triage](.agents/skills/global-repo-triage/SKILL.md); do not expand a single-item request into a sweep |

## Use WinApp CLI proactively

For native Windows UI, debugging and testing, check `Get-Command winapp`, `winapp --version`, relevant `--help` and `winapp --cli-schema` for exact options. Use the relevant [WinApp capabilities](docs/WINAPP_CLI.md): API/UI sample discovery (`find-api`/`find-ui`), UI automation (UIA), crash/debug triage, WinUI DevTools, performance recording and Sandbox. Try these before guessing APIs, inventing tools or declaring inspection unavailable. Report missing tools or unsupported boundaries; install/update only with authority.

Keep `build.ps1`, repository test harnesses and packaging authoritative. Follow host computer-use rules. Select a task-owned process/profile and obtain runtime authority before launch, DevTools injection, package registration, recording or Sandbox preparation. Companion's protocol-bearing manifest rules out `--unique-identity`.

[Choose one Sandbox owner](docs/WINAPP_CLI.md#choose-winapp-sandbox-or-sandbox-mcp). Both tools share one Windows Sandbox slot. Inspect existing state; never adopt or stop another task's guest without authority.

- Use WinApp for package-aware development, not MXC/WSL/Gateway proof.
- Use [sandbox-mcp / sbx](https://github.com/shanselman/sandbox-mcp) for fresh artifacts, dependency and installer audits, explicit network-off runs and installer/uninstaller differences. Never mask missing runtimes with WinApp guest provisioning.

## Gateway MSIX Packaging

Use [openclaw-windows-packaging](https://github.com/openclaw/openclaw-windows-packaging).

## Required Validation After Every Change

After every code change, run the local checks below, then all applicable [targeted checks](#targeted-validation-paths). Required automated and focused tests are mandatory; do not ask to skip them.

### Prepare the checkout and tests

- Use a real full-history Git checkout or linked worktree. GitVersion needs metadata even when tests build product projects. Build workflows require `fetch-depth: 0`. In guests, clone full history at the intended revision before overlaying task-owned changes; source sync alone cannot build. See [#896 (Preflight GitVersion repository history before build)](https://github.com/openclaw/openclaw-windows-node/pull/896).
- Prefer isolated worktrees for PR validation. Use `git-wt` for worktrees and the full Windows Terminal path to launch Terminal (`wt.exe` may resolve to WorkTrunk). For linked worktree tests that discover the repo root, set `OPENCLAW_REPO_ROOT` first, e.g. `$env:OPENCLAW_REPO_ROOT='D:\github\openclaw-windows-node.<worktree-name>'`.
- Missing Windows prerequisites: run `.\scripts\setup-dev.ps1 -CheckOnly`. Only with authorization, install via `.\scripts\setup-dev.ps1`, then rerun validation. `-AgentReadiness` reports optional tools and unverified runtime proof separately without installing or authenticating.
- Isolate Tray tests with a temporary settings directory or set `OPENCLAW_TRAY_DATA_DIR` before process start. Use `new SettingsManager()` only for intentional reads of `%APPDATA%\OpenClawTray\settings.json`.
- **First run:** Without test `bin/`, `dotnet test --no-restore` can exit 0 with “Build succeeded” and no tests. Omit `--no-restore` on the first run or run `dotnet build` on the test project first. Subsequent runs honor `--no-restore`.

### Build, test and report

```powershell
./build.ps1
dotnet test ./tests/OpenClaw.Shared.Tests/OpenClaw.Shared.Tests.csproj --no-restore
dotnet test ./tests/OpenClaw.Tray.Tests/OpenClaw.Tray.Tests.csproj --no-restore
```

CI adds connection, setup, CLI, UI, accessibility, integration and E2E suites. See `docs/TEST_COVERAGE.md` for inventory and `.github/workflows/ci.yml` for the authoritative workflow.

- On failure, fix the cause, rerun the failed command, then repeat all required validation. For locks, stop only a verified task-owned process and rerun. Report other sessions' locks as blockers; never stop their apps or services.
- Report actual execution results before claiming completion. Record focused and suite runs separately with head, command/filter, host and pass/fail/skip counts. Keep original failures alongside reruns and flag unverified lanes.
- An isolated pass never clears a suite or shard failure. Investigate ordering or shared state in the failing batch and rerun that suite or shard. See [#2183 (test(ui): prove search focus and keep the reconnect failure receipts)](https://github.com/openclaw/openclaw-windows-node/pull/2183).

## Targeted Validation Paths

### Windows node CLI

For `winnode`, MCP output or command docs changes, add this to required validation:

```powershell
dotnet test .\tests\OpenClaw.WinNode.Cli.Tests\OpenClaw.WinNode.Cli.Tests.csproj --no-restore
```

### MXC / `system.run` / Windows node command execution

When changing MXC sandboxing, `system.run`, exec approvals, Windows node command execution, gateway setup/connect E2E behavior, or files under `src\OpenClaw.Shared\Mxc`, run:

```powershell
.\scripts\validate-mxc-e2e.ps1
```

The script sets `OPENCLAW_RUN_E2E` and `OPENCLAW_RUN_MXC_E2E` itself, then runs the real WSL Gateway -> Windows node -> `system.run` MXC E2E proofs. It fails if the MXC proof skips. Use `-AllowSkip` only to document that the current host is not MXC-capable; do not report an `-AllowSkip` run as merge validation for MXC-related work.

Without a local MXC host, a maintainer can run the same command on a managed host for an exact maintainer-approved same-repository PR head through the [CI MXC proof lane](docs/PROOF_POOLS.md#run-windows-wsl-mxc-in-ci). Dispatching it needs explicit authority.

## Coding rules

- Keep methods focused. Prefer repository patterns and idiomatic C# over speculative abstractions. Flatten nesting when clearer.
- Prefer explicit, environment-overridable timeout constants to arbitrary literals. Put repeated values in module constants; centralize cross-module constants in a constants file.
- Explain non-obvious ownership, invariants and public usage without restating code. For new modules, add a purpose header and a usage example for the main public functions. Document the primary type/class and public methods called by other modules.

## UI, MCP, and PR Proof

Use the [proof skill](.agents/skills/openclaw-proof-validation/SKILL.md) when a change touches tray UX, Settings, onboarding, chat/canvas, Command Center, Windows node capabilities, MCP, gateway connection/pairing, permissions, diagnostics, or agent-facing instructions. Match evidence to the changed contract; ordinary documentation changes do not require launching the app.

### Collect evidence

- Prefer computer-use as a batched closeout proof pass before PRs. If UI proof is useful mid-development, first ask whether to run computer-use now or provide manual steps so the developer can capture screenshots/output.
- For UI claims, collect current-head visible proof of the active changed state: computer-use screenshot/video, developer-provided screenshot, copied UI diagnostics, or an explicit blocker.
- If the developer captures UI proof manually, run or point them at the current isolated app, provide exact reproduction/capture steps, and verify any PR screenshot/artifact links after updating the PR body.
- For node/MCP changes, prove discovery and invocation with `winnode --list-tools` plus `winnode --command ...`, or raw MCP JSON-RPC `tools/list` plus `tools/call`.
- For gateway-mediated behavior, prove the real gateway path when available; otherwise state the blocker and keep MCP proof.

### Prepare the PR

- Before publishing non-trivial UI, MCP, node-command, setup, pairing, security, permissions or diagnostics changes, run rubber-duck review.
- PRs should include `## Validation` and `## Real behavior proof` and declare proof pools under `## Evidence` (legacy location still supported). Select every applicable ID from [`docs/PROOF_POOLS.md`](docs/PROOF_POOLS.md) or declare `none` with a reason. Show changed behavior directly from the current PR head. Fill `Not verified / blocked` for focused proof or unavailable dependencies.
- When authorized to open a PR, first create a feature branch in a personal fork, then target main.

### New Windows node calls

Every new Windows node call must be exposed, documented, and tested through MCP before completion:

1. Register the capability/command in the tray node capability registry.
2. Add/update `McpToolBridge.CommandDescriptions`.
3. Update `.agents/skills/winnode/SKILL.md`.
4. Add/update capability, MCP bridge, `winnode`, and UI/gateway tests as appropriate.
5. Run required validation and the applicable [Windows node CLI check](#windows-node-cli).

## Active Work Status

Only with authority to update the named issue or PR:

- Apply `status: 🚢 actively landing` while a maintainer or delegated agent actively owns implementation, conflict resolution, validation or merge. It may coexist with contributor labels like `status: 📣 needs proof`.
- Never label queued, parked or indefinitely blocked work. Remove the label on pause, handback to the author, closure or merge.

Include the title after each PR number, e.g. `#1312 (improve(setup): install latest stable Gateway from npm)`.

## User-Facing Copy

Find the copy owner and localization resources first. Choose the simplest fit:

- **Client presentation:** Keep client-owned copy in native `.resw` resources, including Windows labels, welcome guidance, starter prompts and loading/error/compatibility messages. Update all supported languages together. Companion bundles [welcome copy](docs/CHAT_VISUAL_DESIGN.md#controls-and-states) independently of Gateway version. Shared wording alone needs no RPC or catalog.
- **Cross-client copy tied to the installed Gateway:** Prefer an existing supported data contract. For a justified catalog, generate it at build time from the owner's translation sources and package it with that owner. Serve validated, versioned data over the authenticated connection. Never generate translations at launch or fetch repository sources at runtime.
- **Shared contracts:** Load catalogs asynchronously and cache for the connection/package lifetime. Define locale fallback, unsupported-version behavior and disconnect/update invalidation. Render strings as data, never executable UI or code. Test source-to-catalog consistency and consumer failures/fallbacks when introducing a contract.

No em dashes in user-facing prose, including UI, errors, CLI output, notifications and agent-facing help. Use a period, colon, comma, parentheses or simple hyphen. A standalone em dash may indicate unavailable values or status.

## Telemetry Guardrails

Read `docs/TELEMETRY.md` before adding or changing OpenTelemetry configuration, exporters, instrumentation helpers, span attributes, metric tags, or exported log fields.

- Do not add OpenTelemetry SDK/exporter package references to `OpenClaw.Shared`; shared helpers may use `System.Diagnostics.ActivitySource`, `Activity`, and `System.Diagnostics.Metrics` only.
- Do not export user content, prompts, screenshots, file contents, raw command input/output, credentials, API keys, gateway tokens, device tokens, or arbitrary existing local logs.
- Keep telemetry opt-in: an empty endpoint must mean no OpenTelemetry export, and export must go only to the user-configured endpoint.
- Prefer low-cardinality operational diagnostics: operation names, outcomes, durations, counts, protocol choices, and coarse error categories.
- Add focused tests for new span names, metric names, tag keys, log categories, filtering behavior, and endpoint/protocol behavior.
- For exporter or protocol changes, provide current-head collector proof for every affected signal and protocol, or document the blocker.

## Architecture Context for New Agents

Read guides for affected owners and callers, even outside the owner's directory. Follow references across contract boundaries; skip unrelated rows.

| When changing | Required context |
|---|---|
| Any owner named in the living ledger | [ARCHITECTURE.md](docs/ARCHITECTURE.md): read its rows; preserve `authoritative` owners and never re-add `closed` responsibilities |
| Connection, credentials, migration, pairing, or reconnect | [CONNECTION_ARCHITECTURE.md](docs/CONNECTION_ARCHITECTURE.md) |
| MCP hosting or the node/MCP mode matrix | [MCP_MODE.md](docs/MCP_MODE.md) |
| Windows node capabilities or Gateway invocation | [WINDOWS_NODE_TESTING.md](docs/WINDOWS_NODE_TESTING.md) |
| First-run/setup-code/bootstrap pairing | [ONBOARDING_WIZARD.md](docs/ONBOARDING_WIZARD.md) |
| Setup pipeline, rollback, context injection, or setup CLI | [SETUP_ENGINE_REDESIGN.md](docs/SETUP_ENGINE_REDESIGN.md) |
| Multi-line WSL scripts through `RunInWslAsync` | [WSL_EXE_ARGV_PITFALL.md](docs/WSL_EXE_ARGV_PITFALL.md) |

## Architecture Guardrails for Large Refactors

Before editing any listed file, read its `docs/ARCHITECTURE.md` rows. Reject PRs that restore `closed` responsibilities. For every extraction, update the ledger in the same PR: mark the new owner `authoritative` and vacated responsibility `closed`. Add guard tests for high-regression closures.

For `src\OpenClaw.Tray.WinUI\App.xaml.cs` and `src\OpenClaw.Tray.WinUI\Pages\ConnectionPage.xaml.cs`, read the ledger first and reduce responsibilities as follows:

- Prefer completing a real ownership transfer over moving code to partial classes. A new partial file is not progress unless it introduces a narrower owner, pure projection, policy, service, or tested seam.
- Keep `App` as the composition root. Shrink it by delegating cohesive behavior to focused services, but do not relocate startup ordering into another god object.
- Keep `ConnectionPage.xaml.cs` as the WinUI applicator until a pure row/plan/workflow seam exists. Do not move named-control setters into a presenter that just wraps the page.
- Add characterization tests before moving startup, credential, pairing, node/MCP, tray action, or direct-connect rollback behavior. Source-text contract tests are acceptable for WinUI-only seams, but prefer pure unit tests for policies and projections.
- Keep PRs small and reviewable: one seam per PR, with a clear invariant protected by tests. Stop and re-plan if a PR moves hundreds of lines without behavior coverage.
- In PR descriptions and handoffs, name the old owner, new owner, preserved invariant, and validation run so future agents do not reintroduce duplicate paths or grow new god objects.

### Connection and credential invariants

- Gateway credentials are no longer stored in `SettingsData.Token` / `SettingsData.BootstrapToken`. `SettingsManager` may read legacy JSON fields only for one-time migration; new writes must go through `GatewayRegistry`.
- Active gateway records live in `%APPDATA%\OpenClawTray\gateways.json`; per-gateway identity files live under `%APPDATA%\OpenClawTray\gateways\<gateway-id>\device-key-ed25519.json`.
- Credential precedence is device token, then shared gateway token, then bootstrap token. Do not downgrade a paired device from its stored device token back to a bootstrap/shared token.
- `GatewayConnectionManager` owns operator/node connection state. UI surfaces should observe it or call its reconnect/disconnect APIs instead of constructing parallel gateway clients.
- Chat/canvas/tray actions must visibly route users to Connection settings when pairing is incomplete or credentials are missing; avoid silent no-ops.
- MCP-only mode (`EnableMcpServer=true`, `EnableNodeMode=false`) must start local `NodeService` without requiring a gateway credential.

## Autoreview priority

Use `--max-priority P3` with the shared autoreview helper to preserve this
repository's existing P0–P3 review gate. Follow the
[shared skill setup](.agents/skills/autoreview/SKILL.md) before running it.

<!-- colophon:start -->
## Design system

This repository has a living design system at [`DESIGN.md`](DESIGN.md). These files are the **source of truth for design** (tokens, component intent, and principles) and are framework-agnostic. `components.jsonc` shows design intent for preview; it is **not** shipping code.
**Read it before creating or changing any UI.** To ship, port the design into this app's implementation using the port target(s) below. Don't copy `components.jsonc` verbatim.

- `DESIGN.md`: design tokens and rationale: brand, colors, typography, spacing, radii, shadows, principles.
- `.agents/design/components.jsonc`: the component patterns to reuse (structure, variants, states).

Generate UI from these tokens and patterns: use token names (e.g. `accent`, `ink`, spacing step `4`, radius `md`), not raw hex or ad-hoc px; reuse the documented components instead of inventing new ones; honor the brand voice; and avoid the system's listed anti-references. If you need a value the system doesn't cover, add it to `DESIGN.md` rather than hard-coding a one-off.

Use the **Colophon** tool/canvas to inspect, edit, and preview this system when available. Install the optional plugin with `copilot plugin install karkarl/colophon`. Without the extension, read and edit the files directly; Colophon is not required.

**Port targets**: how a design becomes shipping code here (design stays the source of truth; these say what each surface ships as and which reference/skill to port it with):
- Default: ships as Native WinUI 3 / C# (Windows Fluent). Port via https://github.com/microsoft/win-dev-skills (helper agent: win-dev-skills)
- area "chat", components ChatBubble, ChatComposer, ChatThread: ships as Reactor (Microsoft.UI.Reactor). Port via https://github.com/microsoft/microsoft-ui-reactor (no helper agent yet)
- Canonical implementation owner: OpenClaw Windows (openclaw/openclaw-windows-node)
- Examples kept aligned via: Tokens are captured by manual inspection of the app's WinUI 3 XAML/C# Fluent resources; re-inspect and update this file when the app's ThemeResource mappings or SystemAccentColor usage change.

Colors in `DESIGN.md` are **preview-only** swatches. When a color has a `resource` (e.g. a WinUI `ThemeResource` key), bind that resource in code, never hard-code the preview hex, so light, dark, and high-contrast themes stay correct. The shipping implementation is canonical; treat `components.jsonc` and the token values as derived visual examples, not a parallel upstream source.

<sub>Managed by [Colophon](https://github.com/karkarl/colophon). Edit `DESIGN.md` to change the system; this block only points to it.</sub>
<!-- colophon:end -->

## Source comments

- Omit explanatory source comments by default. Use clear names, types and focused tests instead of prose.
- Do not add PR-history notes (`#12345`, "removed old code"), test step narration, regex restatements, or fake/detached `// SAFETY:` labels.
- Never add `@ts-ignore` or `@ts-nocheck` (use `@ts-expect-error` only for negative type tests). Lint disables must name explicit rule(s); never add blanket disables.
- Preserve legal notices, shebangs, consumer-verified machine directives, type tags and public API contract docs. External OS, vendor or protocol constraints that cannot be encoded in code or tests require reviewer verification; do not invent comment tag bypasses.
