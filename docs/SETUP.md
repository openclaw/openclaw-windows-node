# OpenClaw Companion - Installation & Setup Guide

This guide covers installing OpenClaw Companion (Molty) on Windows using the pre-built installer. For building from source, see [DEVELOPMENT.md](../DEVELOPMENT.md).

## Prerequisites

Before installing, make sure you have:

- **Windows 10 (20H2 or later)** or **Windows 11**
- **WebView2 Runtime** - pre-installed on Windows 11 and most up-to-date Windows 10 systems. If missing, download from [Microsoft Edge WebView2](https://developer.microsoft.com/microsoft-edge/webview2/).

You do **not** need a pre-existing local OpenClaw gateway before installing. On first launch, OpenClaw Companion can install a local gateway for you: a native gateway when Windows supports it, or a dedicated WSL gateway otherwise. You can also connect to an existing local, remote, or manually configured gateway. See [Onboarding Wizard](ONBOARDING_WIZARD.md) for the native, install-new-WSL, and connect-existing flows.

New to the OpenClaw roles? Read [Operator and node concepts](OPERATOR_NODE_CONCEPTS.md) for a short glossary of gateway, local WSL gateway, operator, node, pairing, reapproval, and allowlisted node capabilities before starting setup.

## Step-by-Step Installation

### 1. Download the Installer

Download the latest stable installer from the canonical OpenClaw release assets:

| File | Architecture |
|------|-------------|
| [OpenClawCompanion-Setup-x64.exe](https://github.com/openclaw/openclaw-windows-node/releases/latest/download/OpenClawCompanion-Setup-x64.exe) | Intel / AMD (most PCs) |
| [OpenClawCompanion-Setup-arm64.exe](https://github.com/openclaw/openclaw-windows-node/releases/latest/download/OpenClawCompanion-Setup-arm64.exe) | ARM64 (Surface Pro X, Snapdragon laptops) |
| [OpenClawCompanion-SHA256SUMS.txt](https://github.com/openclaw/openclaw-windows-node/releases/latest/download/OpenClawCompanion-SHA256SUMS.txt) | SHA-256 checksums |

If you're unsure, use the **x64** installer.

### 2. Run the Installer

Double-click the downloaded `.exe`. Windows may show a SmartScreen prompt - click **More info → Run anyway** (this is normal for code-signed apps that haven't yet accumulated reputation).

The installer runs without requiring administrator privileges.

### 3. Choose Optional Components

The installer offers optional shortcuts and startup integration:

- **Create Desktop Icon** - adds a shortcut to your desktop.
- **Start OpenClaw Companion when Windows starts** - launches Molty automatically at login (recommended).

### 4. First Launch

After the installer finishes, OpenClaw Companion starts automatically. Look for the OpenClaw icon in the system tray (bottom-right corner of the taskbar, near the clock).

If you don't see it, check the **hidden icons** area (the `^` arrow next to the tray).

The installer also creates a Start Menu group with shortcuts for **OpenClaw Companion**, **OpenClaw Gateway Setup**, **OpenClaw Companion Settings**, **OpenClaw Chat**, **Check for Updates**, and uninstall. The Gateway Setup shortcut launches the bundled local WSL/onboarding setup app.

### 5. Onboarding Wizard

On first launch, Molty opens the onboarding wizard when there is no usable saved gateway connection. The steps below follow the local WSL gateway flow:

1. **Security notice** - Confirms this is a trusted PC before local setup starts.

2. **Welcome** - The wizard first checks whether Windows supports the native gateway, then offers three choices:
   - **Install a local native gateway** is marked **Recommended** when Windows supports it. It installs the OpenClaw Gateway from Microsoft Store and runs it directly on Windows in an isolated session, with no WSL. When native support is unavailable or cannot be verified, the choice stays disabled. The wizard shows guidance for the detected condition, including Windows Update when the required capability is unavailable.
   - **Install a local Gateway (WSL)** installs the app-owned WSL gateway. It is marked **Recommended** when native is unavailable.
   - **Connect to an existing Gateway** connects without installing a gateway on this PC.

   **Remote, local MCP or set up later** below the choices opens other connection options.

   For the role split behind these choices, see [Operator and node concepts](OPERATOR_NODE_CONCEPTS.md).

3. **Capabilities** - Choose a capability profile, review matching Windows permission status, and see exactly what setup will install before anything runs.

4. **Local setup progress** - Installs a fresh app-owned `OpenClawGateway` WSL instance and connects Molty to it. This does not modify an existing user Ubuntu distro.

5. **Gateway installed** - Confirms the private gateway is running and offers **Start OpenClaw onboard**.

6. **OpenClaw onboard** - Gateway-driven provider/model/key setup rendered as a transcript. Recovery options stay available if the gateway wizard needs attention.

7. **All set** - A summary of available features and startup preference. Fresh setup defaults launch-at-startup on; direct OpenClaw onboard preserves any existing startup preference.

After the wizard, the tray icon turns green when connected. You can re-run the wizard or change settings anytime from the tray menu.

## Connect through Cloudflare Access

This workflow connects Companion to an existing remote Gateway protected by
Cloudflare Access. It does not configure a tunnel, change Gateway policy, or
replace SSH setup. It requires a Companion build with **Sign in with Cloudflare**
on the Connection page.

Before starting:

- Install the current [Cloudflare `cloudflared` client](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/downloads/)
  on Windows and make `cloudflared.exe` available on `PATH`. Companion does not
  install it automatically.
- Have the Gateway administrator configure Cloudflare Access and Gateway
  trusted-proxy authentication for your account. The edge must authenticate the
  browser session and pass the verified identity to the Gateway. Follow the
  upstream [Cloudflare Access guide](https://docs.openclaw.ai/gateway/cloudflare-access),
  including trusted proxy boundaries, user restrictions, and
  `gateway.auth.trustedProxy.cloudflareAccessJwt` verification.
- Use a remote HTTPS Gateway address, such as `https://gateway.example.com`.
  This sign-in option does not accept plain HTTP, loopback addresses, URL
  credentials, or an SSH tunnel.

1. In **Settings > Connection**, add or edit the existing Gateway using the
   direct connection form. Enter its HTTPS address.
2. Select **Sign in with Cloudflare** and finish authentication in your browser.
   No Gateway token or setup code needs to be copied between devices.
3. If Companion reports pending approval, approve this PC's device request in
   the Gateway dashboard or with the Gateway's device-approval command.
   Browser sign-in does not automatically approve Windows operator or node
   access. Check both roles when Node Mode is enabled.
4. Confirm the operator connection is connected and, when enabled, the node is
   paired. Node capabilities remain subject to normal Gateway and Windows
   permission policies.

Companion verifies the signed Cloudflare application metadata, the returned
session token, and the browser identity before saving the session with Windows
current-user protection. Both native connections and authenticated media use
that session only for the original HTTPS/WSS authority. Device credentials are
bound to the Cloudflare account and application; signing in as another account
requires fresh pairing rather than reusing the previous account's credentials.

The browser session must remain valid even after device pairing. When it
expires, Companion stops the connection. Edit the saved Gateway and select
**Sign in with Cloudflare** again. This version does not renew sessions
automatically or open a browser during reconnect.

If sign-in fails, verify that the helper is installed, that this is a
Cloudflare Access-protected HTTPS address, and that your account is allowed by
both Cloudflare and the Gateway. Being able to open the dashboard in a browser
does not by itself prove the native app has a valid Access session.

## Tray Icon Status

| Icon colour | Meaning |
|-------------|---------|
| 🟢 Green | Connected to gateway |
| 🟡 Amber | Connecting / reconnecting |
| 🔴 Red | Error |
| ⚫ Grey | Disconnected |

Left-click the icon to open the quick-access menu. Right-click for context options.

## Deep Links

OpenClaw Companion responds to `openclaw://` deep links, which can be invoked from a browser or another app:

| Link | Action |
|------|--------|
| `openclaw://dashboard` | Open the OpenClaw web dashboard |
| `openclaw://dashboard/sessions` | Open the sessions dashboard page |
| `openclaw://dashboard/channels` | Open the channels dashboard page |
| `openclaw://dashboard/skills` | Open the skills dashboard page |
| `openclaw://dashboard/cron` | Open the cron dashboard page |
| `openclaw://chat` | Open the embedded Chat page |
| `openclaw://settings` | Open the Settings page |
| `openclaw://setup` | Open the Setup Wizard |
| `openclaw://commandcenter` | Open Command Center diagnostics |
| `openclaw://activity` | Legacy activity route; opens Sessions, Usage, Systems, or the Gateway dashboard channels path according to `?filter=` |
| `openclaw://history` | Legacy notification-history alias; opens the Gateway dashboard channels path |
| `openclaw://healthcheck` | Run a manual health check |
| `openclaw://check-updates` | Run a manual update check |
| `openclaw://logs` | Open the current tray log file |
| `openclaw://log-folder` | Open the logs folder |
| `openclaw://config` | Open the config folder |
| `openclaw://diagnostics` | Open the diagnostics JSONL folder |
| `openclaw://support-context` | Copy redacted support context |
| `openclaw://debug-bundle` | Copy a combined debug bundle for support |
| `openclaw://browser-setup` | Copy browser.proxy/browser-control setup guidance |
| `openclaw://port-diagnostics` | Copy gateway/browser/tunnel port diagnostics with owner PID stop hints |
| `openclaw://capability-diagnostics` | Copy permissions, allowlist, and parity diagnostics |
| `openclaw://node-inventory` | Copy node capabilities, commands, and policy status |
| `openclaw://channel-summary` | Copy channel health and start/stop availability |
| `openclaw://activity-summary` | Copy recent tray activity for troubleshooting |
| `openclaw://extensibility-summary` | Copy channel, skills, and cron dashboard surface guidance |
| `openclaw://restart-ssh-tunnel` | Restart the tray-managed SSH tunnel when enabled |
| `openclaw://agent?message=Hello` | Send a message directly to the connected gateway |

## Troubleshooting

### Tray icon doesn't appear

1. Check Task Manager for `OpenClaw.Tray.WinUI.exe` - if it's running, the icon may be hidden.
2. Drag the icon out of the hidden overflow area to always show it.
3. If the process isn't running, try launching from Start Menu → **OpenClaw Companion**.

### "WebView2 Runtime is missing" error

Download and install WebView2 from [Microsoft](https://developer.microsoft.com/microsoft-edge/webview2/). The **Evergreen Standalone Installer** is the easiest option.

### Can't connect to gateway

- Verify the gateway URL in Settings (default: `ws://localhost:18789`).
- Make sure the OpenClaw gateway process is running.
- Check Windows Firewall - if your gateway runs on a different machine, allow inbound traffic on port 18789.
- See the log at `%LOCALAPPDATA%\OpenClawTray\openclaw-tray.log` for connection errors.
- For easy-button setup, repair, or remove failures, start with `%LOCALAPPDATA%\OpenClawTray\Logs\Setup\easy-setup-latest.txt`; Copilot CLI/debugging tools can use `%LOCALAPPDATA%\OpenClawTray\Logs\Setup\easy-setup-latest.jsonl`.

### Need to inspect or edit the managed WSL gateway

Local setup creates a locked-down app-owned `OpenClawGateway` distro rather than a general-purpose user Ubuntu profile. Edit `openclaw.json` from inside WSL as the `openclaw` user, and reserve `wsl.exe -d OpenClawGateway --user root -- ...` for protected-file administration. See [Managing the locked-down WSL gateway](WSL_GATEWAY_ADMIN.md) for examples.

### "Not yet paired" message on reconnect

If the tray shows **Pending approval** after reconnecting, run the approval command shown in the tray or log:

```
openclaw devices approve <device-id>
```

See [issue #81](https://github.com/openclaw/openclaw-windows-node/issues/81) for context on this flow.

### Setup code doesn't work

- Make sure you paste the **entire** setup code - it's a single base64url-encoded string.
- Check for accidental leading/trailing whitespace.
- The code must be from a compatible gateway version. Try entering the gateway URL and token manually instead.
- If the easy-button setup flow generated the code, check `%LOCALAPPDATA%\OpenClawTray\Logs\Setup\easy-setup-latest.txt` for the failing phase and next action.

### Connection test fails

- Verify the gateway URL is correct (e.g., `ws://localhost:18789` for local, or the full URL for remote).
- Check that your token is valid and hasn't expired.
- If the gateway is on another machine, ensure Windows Firewall allows traffic on the gateway port.
- See the log at `%LOCALAPPDATA%\OpenClawTray\openclaw-tray.log` for detailed error messages.
- Easy-button setup diagnostics keep per-run JSONL traces at `%LOCALAPPDATA%\OpenClawTray\Logs\Setup\setup-*.jsonl` and update `easy-setup-latest.txt`/`.jsonl` after each run.

### Wizard shows "offline"

The Wizard screen relies on the gateway's wizard protocol. If it shows offline:
- The gateway may not support wizard mode yet - this is fine, configuration can be done later.
- Check that the gateway is running and reachable.
- You can skip the Wizard screen and configure your gateway manually from the tray menu → Settings.

### Settings are not saved

Settings are stored at `%APPDATA%\OpenClawTray\settings.json`. If this file is corrupt, delete it and reconfigure from scratch.

### Auto-start isn't working

1. Open Settings and toggle **Start with Windows** off, then on again.
2. Check `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` for a `OpenClawTray` entry.

## Updating

OpenClaw Companion checks for updates automatically and shows a notification when a new version is available. Click **Update** to download and apply the update. You can also manually check by re-downloading from the [OpenClaw Windows docs](https://docs.openclaw.ai/platforms/windows) or the [latest OpenClaw Windows release](https://github.com/openclaw/openclaw-windows-node/releases/latest).

## Uninstalling

Go to **Settings → Apps → Installed apps**, find **OpenClaw Companion**, and click **Uninstall**. Alternatively, use **Add or Remove Programs** in the Control Panel. You'll be asked whether to also remove the local WSL gateway; choose **Yes** to unregister its WSL distro and generated state, or **No** to leave the gateway and that state in place.

For the **Inno installer**, interactive uninstall offers an unchecked Kokoro download-removal choice, independent of Gateway removal. Continue immediately to keep models, or choose **Check downloaded models** to see exact file paths and measured byte counts before enabling removal. The read-only check runs asynchronously, leaving Cancel available. Cancellation waits for the worker result before closing; an unconfirmed result aborts uninstall rather than enabling removal. Keeping models is the default, including silent uninstall. Only the catalog model and voices files whose current contents match their pinned hashes are eligible; other models, partial downloads, unknown files, shared caches, and directories are kept. Redirected paths, hard links, locked files, and unverified contents are not removed. Store migration or uncertain ownership suppresses removal at its final admission check. A custom `OPENCLAW_TRAY_DATA_DIR` disables this cleanup option.

The model summary distinguishes removed bytes, measured retained catalog files, and files that could not be checked. Other app-data sizes are not scanned, so these numbers are not a total of all retained data. Cancelling the model choice stops uninstall before model removal; cleanup failures leave an incomplete summary rather than a claim that everything was removed. This option does not change MSIX uninstall or the separate Gateway cleanup scope.

Your settings file at `%APPDATA%\OpenClawTray\settings.json` is not removed automatically, and device identity files for gateways unrelated to the one you removed (including per-gateway keys at `%APPDATA%\OpenClawTray\gateways\<gateway-id>\device-key-ed25519.json`) are preserved. Choosing **Yes** also removes the removed gateway's own identity directory. Root operator and node tokens are preserved only while an external gateway record remains; otherwise they are cleared, even if another local or loopback gateway record remains. Delete `%APPDATA%\OpenClawTray\` manually if you want a fully clean uninstall.

For the **Companion MSIX**, managed Gateway cleanup uses a current-user interactive scheduled task that survives Companion removal. Its worker, registration script and versioned `cleanup-host-<hash>.exe` are copied to `%USERPROFILE%\.openclaw-companion\cleanup\<Companion-package-family>\`. The task runs at logon and every minute through a GUI-subsystem helper that starts Windows PowerShell with `CreateNoWindow`, preventing a desktop console from being created. The helper targets the Windows-provided .NET Framework 4.8 and forwards the worker's exit code, recording failures in `cleanup-host-error.txt` beside the worker. It does not depend on VBScript, the Companion's .NET 10 runtime, or an executable inside the removed package. Versioned helper paths allow an updated Companion to refresh the task without overwriting a running helper.

The worker checks Companion package identity, ownership sentinels and removal events, then removes only the recorded owned Gateway resources after confirmed Companion removal. Polling also retries pending cleanup and provides a second absence check at least 30 seconds after the first when removal-event evidence is unavailable. The exact one-minute interval is a cleanup-latency choice, not an AppX requirement; increasing it would only slow cleanup, not prevent a visible launch. Opening an updated packaged Companion refreshes an existing owned cleanup task with the new action. A Gateway-only package update cannot refresh this Companion-owned task.

For the headless dev/WSL CLI uninstall (`--uninstall --dry-run`, then `--confirm-destructive`), see the [uninstall skill](../.agents/skills/uninstall/SKILL.md). For a **clean retest of native Gateway/MXC, Companion, and managed llama.cpp**, use its [hard-clean procedure](../.agents/skills/uninstall/HARD-CLEAN.md). This inventories exact targets and requires confirmation before teardown, package removal, or residual-state deletion. Shared model caches, unrelated profiles, and WSL are preserved unless explicitly included.

On a demo/test device without Copilot, copy [scripts/clean-uninstall.ps1](../scripts/clean-uninstall.ps1) and run it with Windows PowerShell 5.1. Running without arguments previews the scope; `-ConfirmDestructive` applies it. Use `-All` to include dev state, receipt-backed cached models, and owned release/dev WSL distros; add `-ExcludeCachedModels` to preserve external shared cached weights. It still requires `-ConfirmDestructive` to apply and does not discover custom profile paths. Read the [standalone options and preservation rules](../.agents/skills/uninstall/HARD-CLEAN.md#standalone-script-no-copilot-required) before expanding the scope or removing shared model weights.

For leftover Windows isolated-profile registrations, use `-RemoveIsolatedProfilePath` with exact, independently verified disposable paths. This also handles registrations whose directories were manually deleted. Preview first; applying requires elevation as the same affected user. Loaded, special, and ordinary user profiles are rejected, and `-All` never selects these profiles automatically.
