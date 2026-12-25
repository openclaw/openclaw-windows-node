# OpenClaw Windows Hub

![OpenClaw Windows Node banner](docs/assets/readme-banner.jpg)

[![CI](https://img.shields.io/github/actions/workflow/status/openclaw/openclaw-windows-node/ci.yml?branch=main&style=flat-square&label=ci)](https://github.com/openclaw/openclaw-windows-node/actions/workflows/ci.yml)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)
[![Discord](https://img.shields.io/discord/1456350064065904867?label=discord&logo=discord&logoColor=white&color=5865F2&style=flat-square)](https://openclaw.ai/discord?from=github-openclaw-windows-node-readme-badge)

The native Windows companion for [OpenClaw](https://github.com/openclaw/openclaw). Connect your PC to a gateway, chat with your agents, and choose which Windows capabilities they can use.

[Download](https://docs.openclaw.ai/platforms/windows) | [Setup guide](docs/SETUP.md) | [Windows docs](https://docs.openclaw.ai/platforms/windows) | [Support](https://community.openclaw.ai/) | [Discord](https://openclaw.ai/discord?from=github-openclaw-windows-node-readme-nav)

For official OpenClaw support with installation, setup, or usage, visit [community.openclaw.ai](https://community.openclaw.ai/). Use GitHub issues for reproducible bugs and private security reporting for vulnerabilities.

## Install

| Architecture | Installer |
|---|---|
| x64 | [OpenClawCompanion-Setup-x64.exe](https://github.com/openclaw/openclaw-windows-node/releases/latest/download/OpenClawCompanion-Setup-x64.exe) |
| ARM64 | [OpenClawCompanion-Setup-arm64.exe](https://github.com/openclaw/openclaw-windows-node/releases/latest/download/OpenClawCompanion-Setup-arm64.exe) |

Requires Windows 10 20H2 or later, or Windows 11. No source build is required.

On first launch, the setup wizard can install a local gateway or connect OpenClaw Companion to an existing gateway. If you do not have a gateway yet, choose the local option marked **Recommended**:

- **Install a local native gateway** is recommended when Windows supports it. It installs the OpenClaw Gateway from Microsoft Store and runs it directly on Windows in an isolated session, with no WSL.
- **Install a local Gateway (WSL)** is recommended otherwise. It installs a dedicated gateway in an app-owned WSL distro.

See [choosing a gateway on first launch](https://docs.openclaw.ai/platforms/windows#first-launch) for when to pick each option.

## Uninstall

Go to **Settings → Apps → Installed apps**, find **OpenClaw Companion**, and click **Uninstall** (or use **Add or Remove Programs** in Control Panel). You'll be asked whether to also remove the local WSL gateway; choose **Yes** to unregister its WSL distro and the generated files in the generated-data folder, or **No** to leave the gateway and that state in place. Choosing **Yes** also removes the Logs folders under `%APPDATA%\OpenClawTray` and `%LOCALAPPDATA%\OpenClawTray`. It leaves `canvas`, `WebView2`, `native-cli`, and `wsl-keepalive` in the install folder. A custom install folder is not the generated-data folder, so files already there, including `wsl\OpenClawGateway`, stay. The uninstall result and its logs for that run are written in the generated-data folder, not in the custom install folder. A silent uninstall, including the default `winget uninstall`, leaves them in place. To remove them unattended, run `unins000.exe /VERYSILENT /NORESTART /RemoveLocalGateway=yes` from the install folder. Uninstallers from earlier releases, including v2026.11.3 (which the current WinGet package runs) and pre-releases up to v2026.11.12-alpha.1, still remove the gateway on a silent uninstall; to keep it with those versions, uninstall interactively and choose **No**.

Your settings file at `%APPDATA%\OpenClawTray\settings.json` is not removed automatically, and device identity files for gateways unrelated to the one you removed are preserved. Choosing **Yes** also removes the removed gateway's own identity directory under `%APPDATA%\OpenClawTray\gateways\`. Root operator and node tokens are preserved only while an external gateway record remains; otherwise they are cleared, even if another local or loopback gateway record remains. Delete `%APPDATA%\OpenClawTray\` manually for a fully clean uninstall. See [docs/SETUP.md](docs/SETUP.md#uninstalling) for details, including the headless `--uninstall --confirm-destructive` CLI path used for testing.

## 🔌 Node mode (agent control)

Use OpenClaw Companion for normal setup. You should not need to edit `openclaw.json` by hand.

1. Open **Companion Settings…** from the tray menu.
2. Open **Connection** and connect to your gateway. Complete any pending pairing approval shown by the app.
3. Open **Sandbox** and choose how agent-run programs should be contained.
4. Open **Permissions** and turn on **Node mode**.
5. Choose the capabilities this PC should offer. Changes save automatically.
6. Open **Command Center** to verify the node is connected and to resolve any gateway allowlist or reapproval warnings.

Node mode registers this PC as a node and advertises only the capabilities enabled in **Permissions**. Gateway policy and local Windows checks can still block a capability.

### Capabilities

| Capability | What it lets agents do |
|---|---|
| **System tools** | Run shell commands and scripts, subject to local exec approvals and sandbox policy |
| **Browser control** | Drive a compatible Chromium browser on this PC |
| **Camera** | Capture still images and short camera clips |
| **Canvas** | Present and interact with visual content in a hosted window |
| **Screen capture** | Take screenshots and short screen recordings |
| **Location** | Read this PC's approximate location |
| **Text-to-speech** | Speak text aloud through this PC's speakers |
| **Speech-to-text** | Transcribe microphone audio locally |

Notifications and basic device status are available when Node mode is active. Windows may request consent before camera, microphone, location, or screen features can run.

Privacy-sensitive capabilities should stay off unless you intend to use them. This includes camera capture, screen recording, microphone transcription, spoken output, and command execution.

### Gateway approvals and allowlists

OpenClaw applies more than one trust check:

- **Permissions** controls what this PC advertises.
- **Connection** shows pairing and reapproval requests.
- **Command Center** explains commands filtered by gateway policy and provides copyable repair commands for safe capabilities.
- **Config** provides a schema-guided editor for the connected gateway's configuration.

After changing gateway command policy, approve any `pending-reapproval` request shown by the app and reconnect the node. The app never silently opts into privacy-sensitive gateway commands.

<details>
<summary>Advanced: externally managed gateway allowlist shape</summary>

Use your gateway's supported configuration tools when OpenClaw Companion cannot manage that gateway. Preserve existing entries and add only the exact commands you need. Wildcards such as `canvas.*` are not expanded.

```json
{
  "gateway": {
    "nodes": {
      "allowCommands": [
        "system.notify",
        "canvas.present",
        "canvas.hide",
        "screen.snapshot",
        "device.info",
        "device.status"
      ]
    }
  }
}
```

Canonical paired Windows nodes already receive the desktop `system.*` defaults,
including `system.run`, `system.run.prepare`, and `system.which`. Windows still
applies the local **Run system tools** switch, V2 exec approvals, and sandbox
policy. Commands outside the Windows gateway defaults, including
`screen.record`, `camera.snap`, `camera.clip`, `stt.transcribe`, and
`tts.speak`, require deliberate gateway opt-in. Reapprove and reconnect the
node after changing the effective command set.

**Share Windows Ollama** in the Permissions page is a separate opt-in. It
advertises `ollama.models` and `ollama.chat` so the active paired gateway,
whether local or remote, can use an Ollama service running on Windows loopback.
It does not change or reuse the app-managed Local AI gateway provider. Older
gateways require both exact Ollama commands in `gateway.nodes.allowCommands`;
newer gateways with the bundled Ollama plugin can expose them through the
`node_inference` agent tool.

</details>

See [Operator and node concepts](docs/OPERATOR_NODE_CONCEPTS.md) for the pairing and trust model, and [Windows node testing](docs/WINDOWS_NODE_TESTING.md) for command-level reference material.

## Sandbox command execution

The **Sandbox** page controls programs launched through the Windows node's `system.run` capability:

- **Strict** requests no personal-file access and no internet. Necessary Windows runtime reads and private scratch writes remain.
- **Balanced (Default)** reads your user profile and OS-resolved Documents, Desktop, Downloads and configured available OneDrive roots, without personal writes. Internet is on.
- **Open** reads/writes that same user-folder scope, excluding protected sensitive roots. Internet is on.
- Custom controls set folder access, network access, clipboard access, timeout, and output limits.

On supported Windows, `system.run` uses the official `Microsoft.Mxc.Sdk` 1.0.0 and complete BaseContainer admission with protected-folder denies and no host ACL augmentation. There is no Off switch. A positively confirmed unsupported Windows version uses approved direct uncontained execution: Node Sandbox persistently warns and disables its permission controls, without changing saved permissions or command approvals. File, network, clipboard and Windows UI restrictions are not enforced in that mode. Unknown/failed probes, missing SDK components, unsupported policies and native execution failures never downgrade to host execution. Companion's minimum Windows version is unchanged.

> [!WARNING]
> User-folder scope is **not a whole drive, all accounts under `C:\Users`, or arbitrary projects elsewhere**. Redirected personal roots outside your profile are resolved explicitly. Projects outside that scope require custom grants. A missing/inaccessible required folder blocks the affected policy with diagnostics. Node Sandbox shows resolved locations; an unavailable optional OneDrive root is explicitly listed as not included.

No volume-root grants are emitted, including readonly "metadata" grants. Native
testing found that those grants allowed unrelated sibling reads on the tested OS.
Custom supports user-folder readonly access plus selected read/write exceptions.

Presets never bypass approvals. Clipboard and limits remain independent. Windows UI API compatibility is always available inside MXC so PowerShell and console tools can initialize. Win32k syscall blocking is no longer an option; container desktop isolation, desktop/job restrictions and input-injection denial remain in force. Legacy `SystemRunAllowWindowsUi` values are ignored and omitted on the next settings save, without changing other permissions. This does not enable host fallback. OpenClaw settings/credentials, SSH, supported browser profiles and PSReadLine roots remain denied. Explicit cwd must already be granted; omitted cwd uses private scratch. Read-only access does not prevent disclosure over an allowed network. Removing policy on exit does not undo file writes.

This sandbox covers commands run through the Windows node. Commands run directly on the gateway use the gateway's separate security controls.

## Features

- Native tray flyout with gateway, session, usage, channel, node, and activity status
- Companion Settings for connections, permissions, gateway configuration, diagnostics, and updates
- Native Workspace chat with an optional gateway WebView2 fallback
- Global hotkeys: `Ctrl+Alt+Shift+V` for voice and `Ctrl+Alt+;` for Companion Settings
- Command Center diagnostics with copyable repair guidance
- Toast notifications with smart categorization
- WebView2 Canvas and A2UI rendering
- Local MCP server for local tool integrations
- Microsoft Store updates for Store installations; background GitHub Release updates for unpackaged Release installations
- `openclaw://` deep links for automation

### App updates

For a Store-installed Release build, choose **Settings > About > Check for
updates**. Companion checks Microsoft Store and requests its download and
installation flow when an update is available. Save your work before accepting
the Windows prompts: installation may close or restart Companion. Windows
updates the existing package, without running a GitHub installer or migrating
your profile.

Development, Debug and non-Store-signed packages do not use this manual Store
flow. Automatic startup checks still leave packaged updates to Windows. If a
Store operation fails or cannot be confirmed, check **Downloads and updates**
in Microsoft Store. A timeout does not mean deployment stopped; Companion does
not submit another request while its original Store operation is still running.
Settings preparation must finish before the final deadline and window checks.
Closing the owner window before installation prevents dispatch. After dispatch,
closing the window does not cancel Windows deployment. Results remain on About
when reopened; no Store result dialog is placed on a hidden window.

### Useful deep links

| Link | Action |
|---|---|
| `openclaw://settings` | Open Companion Settings |
| `openclaw://setup` | Open the setup wizard |
| `openclaw://chat` | Open Workspace chat |
| `openclaw://commandcenter` | Open Command Center |
| `openclaw://logs` | Open the current log file |
| `openclaw://support-context` | Copy redacted support context |
| `openclaw://capability-diagnostics` | Copy capability and allowlist diagnostics |

Deep links are forwarded through IPC when OpenClaw Companion is already running.

### Local files

| Data | Default path |
|---|---|
| App settings | `%APPDATA%\OpenClawTray\settings.json` |
| Gateway registry | `%APPDATA%\OpenClawTray\gateways.json` |
| Logs | `%LOCALAPPDATA%\OpenClawTray\openclaw-tray.log` |
| Exec approvals | `%APPDATA%\OpenClawTray\exec-approvals.json` |

The default local gateway URL is `ws://localhost:18789`.

## For contributors

### Projects

| Project | Purpose |
|---|---|
| **OpenClaw.Tray.WinUI** | WinUI 3 tray app and Companion Settings |
| **OpenClaw.Connection** | Gateway registry, credential resolution, and connection manager |
| **OpenClaw.Shared** | Gateway client, Windows capabilities, diagnostics, and MCP bridge |
| **OpenClaw.Chat** | Native chat model and timeline reducer |
| **OpenClaw.WinNode.Cli** | `winnode` CLI for local Windows node and MCP invocation |
| **OpenClaw.SetupEngine** | WSL gateway installation and setup-code pairing |
| **OpenClaw.SetupEngine.UI** | WinUI setup wizard pages |
| **OpenClaw.Cli** | Gateway WebSocket validation CLI |
| **OpenClawTray.FunctionalUI** | Declarative WinUI helpers used by newer surfaces |

### Prepare the checkout

```powershell
.\scripts\setup-dev.ps1
.\scripts\setup-dev.ps1 -CheckOnly
.\scripts\setup-dev.ps1 -RunValidation
```

Local x64 app builds also need Visual Studio's **C++ Redistributable Update**
component (`Microsoft.VisualStudio.Component.VC.Redist.14.Latest`). Install or
update it through the Visual Studio Installer. The standalone VC++ Redistributable
does not provide the app-local DLLs that these builds copy. `-CheckOnly` checks
the same runtime resolver as the app build and rejects a missing or outdated component.

### Build

```powershell
.\build.ps1
.\build.ps1 -Project WinUI
.\build.ps1 -CheckOnly
```

Direct WinUI builds require a runtime identifier:

```powershell
.\scripts\Initialize-ReactorPackages.ps1
dotnet build .\src\OpenClaw.Tray.WinUI\OpenClaw.Tray.WinUI.csproj -r win-x64
dotnet build .\src\OpenClaw.Tray.WinUI\OpenClaw.Tray.WinUI.csproj -r win-arm64
dotnet build .\src\OpenClaw.Tray.WinUI\OpenClaw.Tray.WinUI.csproj -r win-x64 -p:PackageMsix=true
```

The initializer verifies the published Reactor packages in the repository-local
feed selected by `NuGet.Config`. Run it before direct restore/build/run commands
or the first Visual Studio restore. `build.ps1` and `run-app-local.ps1` perform
this step automatically when building; `-NoBuild` uses existing output without
acquiring packages. No global NuGet configuration or cache is changed.

### Run

```powershell
.\run-app-local.ps1
.\run-app-local.ps1 -NoBuild
.\run-app-local.ps1 -Isolated
.\run-app-local.ps1 -Dev -Isolated
.\run-app-local.ps1 -Configuration Release -Isolated -UpdateChannel alpha
```

### Test

Set the repository root explicitly so tests also work in linked worktrees:

```powershell
$env:OPENCLAW_REPO_ROOT = (Get-Location).Path
dotnet test .\tests\OpenClaw.Shared.Tests\OpenClaw.Shared.Tests.csproj
dotnet test .\tests\OpenClaw.Tray.Tests\OpenClaw.Tray.Tests.csproj
```

These commands restore and build the test projects when needed. Use `--no-restore` only after each test project has built successfully in the current worktree.

For code changes, also run the full build above and the
[applicable validation paths](docs/TEST_COVERAGE.md#formal-validation-paths).
Use the [read-only validation plan](docs/TEST_COVERAGE.md#explain-the-validation-plan)
to understand hosted CI lanes, required local checks, and custom proof.
An exit code without a fresh report and actual execution is not test evidence.

### Documentation

| Topic | Document |
|---|---|
| Architecture ownership | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| Audio model asset integrity | [docs/AUDIO_MODEL_ASSETS.md](docs/AUDIO_MODEL_ASSETS.md) |
| Connection and pairing | [docs/CONNECTION_ARCHITECTURE.md](docs/CONNECTION_ARCHITECTURE.md) |
| Gateway, node, and exec flow FAQ | [docs/OPENCLAW_GATEWAY_NODE_EXEC_FAQ.md](docs/OPENCLAW_GATEWAY_NODE_EXEC_FAQ.md) |
| Onboarding wizard | [docs/ONBOARDING_WIZARD.md](docs/ONBOARDING_WIZARD.md) |
| Windows node behavior | [docs/WINDOWS_NODE_TESTING.md](docs/WINDOWS_NODE_TESTING.md) |
| Local MCP mode | [docs/MCP_MODE.md](docs/MCP_MODE.md) |
| Managed WSL gateway | [docs/WSL_GATEWAY_ADMIN.md](docs/WSL_GATEWAY_ADMIN.md) |
| Development | [DEVELOPMENT.md](DEVELOPMENT.md) |
| Coding-agent task routes | [AGENTS.md](AGENTS.md#working-agreement) |
| Writing or restructuring documentation | [docs/AGENTS.md](docs/AGENTS.md) |
| Tests, fixtures, and validation selection | [docs/TEST_COVERAGE.md](docs/TEST_COVERAGE.md) |
| Custom proof and evidence boundaries | [docs/PROOF_POOLS.md](docs/PROOF_POOLS.md) |
| Agent readiness and workflow checks | [docs/AGENT_WORKFLOWS.md](docs/AGENT_WORKFLOWS.md) |

## License

[MIT](LICENSE)

## Managed Local AI profiles

Local AI selects a compatible runtime/model profile for detected hardware and
explains when it chooses a smaller profile. Windows x64 NVIDIA GPUs with 8 GiB
VRAM can use the experimental Bonsai 2 27B profile. Inkling 2 Mini, with
vision, is the default on 16 GB and 24 GB discrete NVIDIA GPUs and on the 32 GB
RTX Spark, and an option where Qwen4 35B-A3B stays the default. See
[profile requirements and verified sources](docs/LOCAL_AI_PROFILES.md).
