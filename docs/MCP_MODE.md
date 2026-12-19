# Local MCP Mode

**Status:** Implemented. For the common development/debugging path, start with
the [local MCP guide](../.agents/skills/windows-app-mcp/SKILL.md). This page
describes the transport, authentication, mode matrix, and implementation contract.

## Summary

The Windows tray app now ships a **local Model Context Protocol (MCP) server** alongside its existing OpenClaw gateway client. Node capabilities the agent reaches over the OpenClaw gateway WebSocket (`system.*`, `screen.*`, `canvas.*`, `camera.*`, `location.get`, `tts.*`, `stt.*`, and `device.*`) are advertised, on the same machine, as MCP tools over `http://127.0.0.1:8765/`. `browser.proxy` is not in that MCP-only set. `BrowserProxyActivation` registers it only when the toggle is on, a gateway client is attached, the shared gateway token is set, and the browser endpoint is verified. Local-only `app.*` and `app.connection.*` tools are also exposed to MCP clients for tray automation and connection/pairing workflows. Those are not registered with the remote gateway node transport.

This means any local MCP client (Claude Desktop, Claude Code, Cursor, an MCP-aware CLI, a custom dev script) can reach into the running tray and drive Windows-native capabilities directly, without an OpenClaw gateway in the loop. The tray app can run in **MCP-only mode** with no gateway connection at all.

MCP and Gateway node mode share capability dispatch rather than maintaining
separate implementations. A new command still needs registration, curated MCP
descriptions, the shipped `winnode` reference, tests, and applicable live proof.
Follow the [new-command checklist](../AGENTS.md#ui-mcp-and-pr-proof).

## Goals

1. **Capability registration and transport scope.** Most capabilities are shared between the Gateway WebSocket and local MCP HTTP. The proposed exception is `mcp.tools.call.v1`. Only the Gateway can confirm current tool permissions, so the local listener and winnode cannot list or invoke this command. See [node-hosted MCP](#publish-local-mcp-tools-to-a-paired-gateway).
2. **Local-first development.** Capabilities can be exercised on Windows without standing up an OpenClaw gateway, without an account, without a gateway token, without pairing, and without a tunnel.
3. **Make MCP clients first-class consumers** of the OpenClaw native node, not afterthoughts. The tooling investment in capabilities (camera consent flows, exec approval policy, canvas WebView2 plumbing) pays off in both directions: agent-via-gateway and agent-via-local-MCP.

## Non-goals (for this iteration)

- **No remote authentication.** Loopback bind + Origin/Host checks keep the endpoint unreachable from any other machine. A local bearer token guards against untrusted local processes on the same box (see [Authentication](#authentication) below). We will revisit ACLs / multi-user when we want remote MCP, multiple users on one box, or shared dev VMs.
- **No SSE or second listener.** Unary calls remain plain JSON-RPC. Optional file
  duplex uses the authenticated bounded polling extension below.
- **No per-tool input schemas.** Capabilities don't expose schemas; MCP `inputSchema` is permissive (`{type: "object", additionalProperties: true}`). When/if `INodeCapability` grows a schema property, the MCP bridge picks it up with no other changes.
- **No port configuration UI.** Default `8765` is hardcoded. Easy to lift into `SettingsManager` later.

## Architecture

### Single capability registry, two transports

![Single capability registry, two transports](diagrams/mcp-mode-dual-transport.svg)

[Edit the dual-transport diagram](diagrams/mcp-mode-dual-transport.excalidraw).

The capability list lives on `NodeService`, *not* on `WindowsNodeClient`. That single change is what makes MCP-only mode possible: the gateway client is now optional. When it exists, `Register(cap)` pushes capabilities into both the local list and the gateway client's registration message. When it doesn't (MCP-only), capabilities still populate the local list and the MCP bridge serves them.

### MCP bridge

`OpenClaw.Shared/Mcp/McpToolBridge.cs` is transport-agnostic JSON-RPC 2.0. It implements:

- `initialize` - protocol version `2024-11-05`, server info.
- `tools/list` - flattens `_capabilities` into MCP tools. Tool name = command name (`"screen.snapshot"`); known commands get curated descriptions from `McpToolBridge.CommandDescriptions`; unknown commands fall back to `"{category} capability: {command}"`. `inputSchema` is permissive.
- `tools/call` - finds the capability via `INodeCapability.CanHandle(name)`, builds a `NodeInvokeRequest` (the same struct the gateway path uses), calls `ExecuteAsync`, wraps the result as MCP `content[].text`. Tool failures come back as `result.isError = true`, not JSON-RPC errors (per MCP spec - JSON-RPC errors are reserved for protocol issues).
- `ping`, `notifications/initialized` - protocol housekeeping.
- `notifications/cancelled` - cancels the active request whose JSON-RPC ID is
  supplied as `params.requestId`. A cancelled `tools/call` completes with an MCP
  tool error containing `cancelled`. If concurrent HTTP scheduling processes
  cancellation just before an already-sent call registers, the notification
  records a pending cancellation for five seconds. The first matching
  registration atomically consumes that tombstone and returns `cancelled` before
  capability execution begins, so correctness does not depend on scheduler
  timing. Repeated notifications for the same pending ID do not extend its
  original five-second lifetime. Pending cancellations and recent-completion
  guards are each capped at 1,024 entries;
  expired entries are pruned first and the oldest remaining entry is evicted at
  capacity. Because JSON-RPC IDs are client-scoped but this stateless HTTP
  transport has no client identity, duplicate active IDs are allowed and
  cancellation is ignored when more than one active call matches; this prevents
  one local client from cancelling another client when the collision is already
  observable. Request matching uses the decoded JSON string value or normalized
  arbitrary-precision JSON number value, while preserving the distinction
  between string and numeric IDs. A tombstone cannot predict a later
  cross-client ID collision, so it cancels the first matching registration;
  complete isolation would require client identity in the transport. A recent
  completion guard also prevents a late notification from poisoning immediate
  ID reuse.

The bridge takes a `Func<IReadOnlyList<INodeCapability>>` rather than a snapshot. Every `tools/list` re-reads the live list. This is what guarantees zero-cost capability addition - register a new capability after server start and it appears on the next `tools/list`.

The System tools permission is also read live by the retained system capability.
Turning it Off removes `system.run` and `system.run.prepare` from local discovery
and rejects new calls without waiting for Gateway reconnect to rebuild registration.
Re-enabling takes effect only after settings persistence succeeds, so a failed
save cannot temporarily grant execution permission.
Approved requests recheck this permission after authorization and at the runner's
prelaunch revalidation boundary. This does not terminate an already-running command;
cancellation remains a separate operation.

Cancellation is cooperative and uses the same `CancellationToken` capability
contract as the gateway transport. Screen and camera operations propagate the
token through recording consent/countdown, camera admission, capture waits, and
recording shutdown. The HTTP request deadline remains a separate safety bound;
no command-specific transport deadlines are applied.

### HTTP transport

`OpenClaw.Shared/Mcp/McpHttpServer.cs` is `System.Net.HttpListener` bound to `http://127.0.0.1:8765/`. Loopback-only by construction; not reachable from any other machine even with firewall holes. A defensive `IPAddress.IsLoopback` check on each request acts as belt-and-suspenders.

`GET /` returns a friendly text probe. `POST /` is JSON-RPC. Anything else → `405`. When a bearer token is configured, every verb must pass the token gate before method dispatch.

### File channel extension v1

This OpenClaw-specific extension is advertised by `initialize` under
`capabilities.experimental["openclaw/file-channel"]`. It is not an MCP standard.
The existing authenticated HTTP listener serves it; no SSE, second port, or
WebSocket binary frames are involved. Clients not implementing it retain unary
file commands and preflight. Explicit binary/create execution requires a channel.

1. Call `openclaw/files/open` with
   `{v:1,command:"file.fetch"|"file.create",requestId:"unique-call-id",timeoutMs:60000}`.
   Retain the unpredictable `lease` from the response.
2. Attach once to the real `tools/call` with that exact JSON-RPC request ID and
   command. Put `{v:1,lease}` in `params._meta["openclaw/file-channel"]`, **not**
   inside canonical command `arguments`.
3. Call `openclaw/files/poll` with `{v:1,lease,ack:0}`. Polls return immediately
   with `{v:1,frames:[{seq,payloadJSON}],completed}`. Each subsequent `ack` is the
   next output sequence after consumed frames. Unacknowledged frames are retained;
   retry a lost poll with the same cursor. Polls are not long-lived handlers.
4. Feed received JSON strings to the v1 framing parser. Send framed input with
   `openclaw/files/input` and `{v:1,lease,seq:0,payloadJSON:"..."}`. Input sequence
   increases per frame. Retrying the immediately preceding identical input is
   idempotent; changed or out-of-order input closes the transfer.
5. Call `openclaw/files/close` with `{v:1,lease}` on completion or cancellation.
   Timeout (at most ten minutes), token replacement, profile/server teardown also
   cancel channels. Sandbox settings changes do not cancel admitted work.

The HTTP server snapshots the bearer and file-channel epoch as one immutable
authentication generation. Rotation first invalidates existing channels, then
publishes the replacement generation. Requests holding an older snapshot cannot
open or attach channels in the new generation, including requests concurrent
with rotation.

Frames match upstream `82df040c9c584fce0decbac9ebf260ec134e04c4`:
`{v:1,kind:"ready"}` or
`{v:1,kind:"data",message:0,index:0,last:true,data:"canonical-padded-base64"}`.
Exact keys, safe integer counters, strict ordering, 8192-byte nonfinal fragments
and a 16384-byte UTF-8 wire cap are enforced. File logical messages cap at 1 MiB.
Pre-listener buffering caps at eight messages and 1 MiB including unfinished
messages; active asynchronous delivery caps at eight messages and 2 MiB.
Readiness is sent only after the worker registers its listener. Fetch receives
opaque UTF-8 `start`, then repeatedly emits a nonempty logical message of up to
1 MiB and waits for an opaque UTF-8 `ack` before reading the next chunk. The client
must acknowledge every logical message, including the last, independently of
the wire-frame polling cursor above. An empty file still requires `start` but
emits no data messages and expects no `ack`. Fetch completes with the command
result; it does not send an empty EOF message. Create receives messages, ACKs
each nonempty one, and verifies size/hash at empty-message EOF. The client need
not send reciprocal readiness.

Gateway output sends at most sixteen ordered wire frames before waiting for
all correlated progress responses. Readiness still waits for its response before
delivering buffered input. Heartbeats share the same sequence and send gate.
This does not change the wire format or the logical-message `ack` requirement.
Local MCP retains its existing cursor-based backpressure.

There are four leases/streaming handlers, sixteen ordinary tool handlers, eight
independent control handlers, and thirty-two bounded ingress readers. Authentication
and bounded parsing precede classification; full tool slots cannot consume the
control slots needed for ACK/cancellation. Each output queue retains at most
sixteen wire frames and backpressures producers until a poll acknowledges them.

Normal bodies remain capped at 4 MiB. A client declaring an implemented file
command in `X-OpenClaw-File-Command` gets a file-specific bounded allowance
(`FileTransportJson.EnvelopeBytes`); the parsed `tools/call` command must match.
Only two unary file envelopes/results can be retained concurrently; declared
streaming calls release that reservation after their bounded metadata is parsed.
Responses use a
separate bounded file allowance accounting for base64 and nested MCP text.
The file response bound does not apply to other tools; their previous response
contract remains unchanged. File requests cannot escape their depth/size bounds
through generic JSON fallback. Gateway file results use the same command-specific
classification, including unary/preflight calls. Generic Gateway results retain
their original serializer casing, depth and escaping. Invalid or oversized file
result serialization settles the invoke with an explicit error on either
Gateway invoke envelope.
`winnode` sends this declaration automatically for file calls and supports
`--input-file` / no-clobber `--output-file`; see its shipped command reference.

Gateway transport uses the same frame parser with correlated
`node.invoke.progress` RPC acknowledgments, ordered `node.invoke.input` events
(`id`, not `invokeId`), and separate `node.invoke.cancel` events. Five-second
empty progress heartbeats share the progress sequence. Connection generation,
target node, deadline and cancellation are checked independently from file
arguments. Plugin inner failures remain unchanged on the Gateway wire but count
as telemetry failures and MCP `isError`, giving the CLI a nonzero exit.

## Authentication

The HTTP transport requires a bearer token on every request. Defense-in-depth on top of loopback bind + Origin/Host checks: if an attacker can run code in *any* local user context they can reach `127.0.0.1:8765`, so we don't want the listener to be open-by-construction.

**Where the token lives.** `%APPDATA%\OpenClawTray\mcp-token.txt`. The exact path is composed by `NodeService.McpTokenPath` from `SettingsManager.SettingsDirectoryPath`, so the test-suite override `OPENCLAW_TRAY_DATA_DIR` isolates the token file too. The file inherits the parent directory's ACL - by default only the current user (and SYSTEM/Administrators) can read it.

**When it's created.** Lazily, on the first `NodeService.StartMcpServer()` call - i.e. the first time the user enables Local MCP Server in Settings and saves. **Until that toggle has been on at least once, the file does not exist.** This trips up users who try to grab the token before flipping the switch.

**How long it is.** 32 bytes of CSPRNG output, base64url-encoded with padding stripped → **43 ASCII characters** (~256 bits of entropy). See `McpAuthToken.Generate()`.

**Lifetime.** The token is **persistent across tray restarts**. It's only regenerated if the file is deleted or its contents are emptied. There is no automatic rotation.

**On the wire.** Every request must carry `Authorization: Bearer <token>` when the server has a configured token. Missing or wrong token → `401 Unauthorized` with no body. `GET /` remains a "yes I'm here" probe after auth passes.

**How users find it.** Settings > Permissions > Integrations > Local MCP Server
shows the endpoint and status, with **Copy token** and **Copy URL** actions.
Agents should read the selected profile's token file without printing it rather
than placing the token in a prompt or command line. For clients that require a
literal bearer value in configuration, use Copy token and keep that
configuration private.

### Settings model

Two independent toggles in `SettingsData`:

```csharp
public bool EnableNodeMode { get; set; }      // open WebSocket to gateway
public bool EnableMcpServer { get; set; }     // run local MCP HTTP server
```

| `EnableNodeMode` | `EnableMcpServer` | Behavior |
|---|---|---|
| false | false | Operator-only (legacy default) |
| false | true | **MCP server only, no gateway** |
| true | false | Gateway node, no MCP |
| true | true | Gateway node + MCP |

The Local MCP Server control lives in Permissions > Integrations. Its endpoint
and status describe the actual selected app instance. The two flags above remain
independent; a running MCP-only listener is not evidence of Gateway pairing.

A legacy `McpOnlyMode` field is migrated automatically on load and never re-written.

MCP startup is reported from the actual listener state. `NodeService.McpStartupError` is populated when capability registration or the HTTP listener fails, and MCP-only startup is not treated as successful unless the loopback MCP server is running. Tray, Permissions, and Command Center surfaces show local MCP-only separately from gateway connectivity so a working local MCP listener is never presented as a gateway connection.

## Why this matters

### Testing

The tray's most interesting code lives in capabilities: `system.run` (official MXC SDK execution on supported Windows, positive unsupported-OS compatibility, and the V2 exec-approval coordinator), `screen.snapshot` (Windows.Graphics.Capture + GraphicsCapturePicker), `canvas.*` (WebView2 with trusted origin enforcement), `camera.snap`/`camera.clip` (MediaCapture + consent prompt), and `location.get` (Windows.Devices.Geolocation). These have Windows-only behavior; unit tests do not substitute for native runtime proof.

Local MCP changes that. Concrete benefits:

- **Manual smoke tests in seconds.** `curl -s -X POST http://127.0.0.1:8765/ -H "Authorization: Bearer <token>" -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'` validates that the capability dispatch path works, the WinUI dispatcher marshaling is correct, the result shape matches expectations. No gateway, no gateway token, no pairing, no SSH tunnel.
- **Reproducible bug reports.** A repro becomes a `tools/call` body the bug filer can paste verbatim. No "what was the gateway doing at the time."
- **Integration tests against a real instance.** `tests/OpenClaw.Tray.IntegrationTests` (for example `McpHttpServerIntegrationTests`) spawns the tray and drives MCP JSON-RPC over HTTP when `OPENCLAW_RUN_INTEGRATION=1`. The same requests a developer runs by hand are the ones these tests send. The bridge logic - `McpToolBridge` - is also covered by `McpToolBridgeTests` with no UI involvement.
- **Coverage for the dispatch path itself.** `WindowsNodeClient`'s capability-routing logic (`CanHandle` → `ExecuteAsync`) was previously only exercised against a live gateway. The MCP server hits the same code paths, so any local MCP test is implicit coverage of the gateway dispatch.
- **Bridge unit tests already exist.** `tests/OpenClaw.Shared.Tests/McpToolBridgeTests.cs` covers initialize, tools/list, runtime capability registration, tool calls, unknown tools, capability failures, JSON-RPC unknown method, notifications, and parse errors. These are pure C# unit tests with fake capabilities - no HTTP, no UI, no gateway.

### Access from CLIs and agents

The exact same node tools the OpenClaw gateway uses are now invocable by any local MCP-aware client:

- **Claude Code** (this CLI). Add to `~/.claude.json` or per-project `.mcp.json`:

  ```json
  {
    "mcpServers": {
      "openclaw-tray": {
        "type": "http",
        "url": "http://127.0.0.1:8765/"
      }
    }
  }
  ```

  The agent then sees `screen.snapshot`, `system.run`, `canvas.*`, etc. as tools, with whatever arguments the capability accepts.

- **Claude Desktop.** Same config shape under MCP servers.
- **Cursor.** Same.
- **GitHub Copilot CLI / Copilot in the terminal.** As MCP support lands in those clients, the endpoint is already there.
- **Custom dev scripts.** Anything that can speak HTTP + JSON-RPC. A 30-line Python or Node helper can drive the entire capability surface.

In all cases the user gets a Windows-native agent experience without OpenClaw infrastructure. They can be entirely offline w.r.t. an OpenClaw gateway and still hand the LLM a working set of "do something on my Windows box" tools.

### Current command surface

The canonical command descriptions live in `OpenClaw.Shared\Mcp\McpToolBridge.CommandDescriptions`; `OpenClaw.WinNode.Cli.Tests\SkillMdDriftTests` keeps `.agents\skills\winnode\SKILL.md` in sync with that documented capability surface. The live `tools/list` output may also include newly registered capabilities with fallback descriptions before prose is updated.

Gateway/node command groups currently include:

- `system.notify`, `system.run`, `system.run.prepare`, `system.which`, `system.execApprovals.get`, `system.execApprovals.set`
- `canvas.present`, `canvas.hide`, `canvas.navigate`, `canvas.eval`, `canvas.snapshot`, `canvas.a2ui.push`, `canvas.a2ui.reset`, `canvas.a2ui.dump`, `canvas.caps`, `canvas.a2ui.pushJSONL`
- `screen.snapshot`, `screen.record`
- `camera.list`, `camera.snap`, `camera.clip`
- `stt.transcribe`, `stt.listen`, `stt.status`
- `tts.speak`, `tts.status`
- `location.get`
- `device.info`, `device.status`
- `browser.proxy` (omitted from `tools/list` until `BrowserProxyActivation` is `RegistrationBlock.None`: toggle on, gateway client attached, shared gateway token set, browser endpoint verified. MCP-only mode has no gateway client, so `winnode --command browser.proxy` returns `Unknown tool: browser.proxy`.)

Local MCP-only app control commands currently include:

- `app.navigate`, `app.status`, `app.sessions`, `app.agents`, `app.nodes`, `app.config.get`, `app.settings.get`, `app.settings.set`, `app.menu`, `app.search`, `app.dashboard.url`
- Chat automation: `app.chat.snapshot`, `app.chat.send`, `app.chat.reset`
- Connection diagnostics/automation: `app.connection.status`, `app.connection.gateways`, `app.connection.applySetupCode`, `app.connection.connectSharedToken`, `app.connection.pendingApprovals`, `app.connection.approveDevicePairing`, `app.connection.rejectDevicePairing`, `app.connection.approveNodePairing`, `app.connection.rejectNodePairing`, `app.connection.reconnect`, `app.connection.reconnectNode`

For connection troubleshooting, prefer `app.connection.status` over the older
`app.status` summary. It is read-only and returns the manager-owned
operator/node snapshot, active gateway metadata, credential source/status,
MCP listener state, browser-proxy shared-token caveat, pending approval commands,
retry hints inferred from recent diagnostics, and recent diagnostic events.
`app.connection.gateways` lists saved gateway records with credential presence
booleans only; it never returns token values.

Example chat automation smoke:

```powershell
winnode --command app.chat.send --params '{"message":"hello from local MCP"}'
```

### Dev acceleration when building new features

This is the strongest argument for making MCP a first-class citizen, not an afterthought.

When a contributor adds a new capability - say, `clipboard.read`, `clipboard.write`, `windows.list`, `audio.transcribe`, `git.status`, `office.draft_email` - today the workflow looks like:

1. Implement `INodeCapability`.
2. Wire it into `NodeService.RegisterCapabilities()`.
3. Stand up a gateway, authenticate, pair the device, etc., to test.
4. Drive the capability from within an agent conversation, observing logs and taking screenshots to confirm correctness.

With MCP in-process the workflow shortens to:

1. Implement `INodeCapability`.
2. Wire it into `NodeService.RegisterCapabilities()`.
3. Restart the tray and verify the locally registered tool with authenticated `tools/list` and `tools/call`. Gateway-only commands remain unavailable through this transport.

The dev loop for capabilities is now identical to the dev loop for any local HTTP server: edit, restart, hit the endpoint with the local MCP bearer token, observe. No gateway, no agent, no gateway auth.

This compounds when you stack it with Claude Code or Cursor on the same machine. A contributor can:

- Open the repo in their IDE.
- Run the tray with `EnableMcpServer = true`.
- Have Claude Code connected to the same MCP endpoint.
- Iterate on a new capability while the agent - using that very capability - helps drive the iteration. The capability under development can be invoked by the assistant on the next turn after a tray restart. That's a tight self-hosted feedback loop.

It also reduces the cost of "speculative" capabilities. Today, adding a capability has a tax: it must be useful enough to justify the extra surface in the gateway/agent stack. With local MCP, a contributor can build a capability speculatively, validate it against their own MCP-aware agent, and only later decide whether to formalize it for gateway use. That lowers the bar for experimentation.

## Security model

The server is built on several defensive layers, not just one. Loopback alone is *not* sufficient - a browser tab the user opens is also on the loopback interface, so a malicious page could otherwise reach `http://127.0.0.1:8765/` directly.

1. **Loopback bind.** `HttpListener` is registered with the prefix `http://127.0.0.1:8765/`. The Windows kernel binds the listening socket to the loopback interface only - packets from other interfaces are not delivered to it. Firewall configuration is irrelevant. Defends against: another machine on the network.
2. **Defensive `IsLoopback` check.** Each incoming request validates `ctx.Request.RemoteEndPoint.Address`. Belt-and-suspenders for #1.
3. **CSRF / browser gate.** Each request is rejected if any of the following holds:
   - the request carries an `Origin` header (real MCP clients - Claude Desktop, Cursor, Claude Code, curl - never send `Origin`; browsers always do for cross-origin fetches);
   - the `Host` header is anything other than `127.0.0.1[:port]` or `localhost[:port]` (defends against DNS-rebinding pivots);
   - on `POST`, the `Content-Type` is anything other than `application/json` (forces a CORS preflight from a browser, which we never satisfy).
   - the request body exceeds 4 MiB (DoS / OOM cap).

   Together these three checks force a malicious cross-origin browser fetch into a CORS preflight that we deliberately do not honor (no `Access-Control-Allow-*` is ever emitted), so the actual call is blocked before reaching capability code.
4. **Bearer token.** Every request must include the persistent local MCP bearer token (`Authorization: Bearer <token>`) once the server has created `%APPDATA%\OpenClawTray\mcp-token.txt`. This blocks drive-by local clients that know the port but cannot read the per-user token file.
5. **Concurrency cap.** A semaphore limits in-flight handlers to 8. A misbehaving local client cannot pin every threadpool thread on long-running screen/camera calls.
6. **Capability-level controls remain in force.** The V2 exec-approval coordinator still gates `system.run`. Camera and screen capture still go through Windows consent flows. MCP doesn't bypass any of those.

`system.run` uses MXC on supported Windows. A positive unsupported-Windows OS
verdict instead selects approved direct uncontained execution, with a persistent
Node Sandbox warning and disabled permission controls. Sandbox file/network/
clipboard/UI restrictions are not enforced there; command approvals, deadlines,
bounded output and prelaunch revalidation remain active. SDK failures, unknown
probes, unsupported scopes and stale
permissions return an MCP tool result with `isError=true`, not a success-shaped
exit payload. A process that actually exits nonzero retains the existing
`stdout`, `stderr`, `exitCode`, `timedOut`, `success`, `durationMs` payload.
Cancellation propagates through the V2 prompt and revalidation to explicit
contained-process termination. A late native launch remains owned until its
streams, process and scratch are safely disposed. No policy-change global
cancellation is performed. Balanced/Open scope is the OS user profile plus
resolved redirected personal folders, not a drive or all users. Custom project
grants are explicit. No volume-root readonly grants are added.

**Authentication is local bearer-token based.** The token is persistent, generated by the tray, stored in the current user's OpenClawTray data directory, and verified before MCP method dispatch. It is defense-in-depth rather than a hard sandbox boundary: a malicious process already running as the same user may still be able to read user-profile files or invoke native APIs directly. If we need stronger isolation for shared machines or low-trust local processes, the next step is scoped or per-call tokens issued by the tray, not URL ACLs or HTTPS - both add deployment pain without solving the same-user trust problem.

### Verifying the gate

These should all be **rejected** with `403 Forbidden`:

```powershell
# Browser pretending to come from another origin
curl -X POST http://127.0.0.1:8765/ -H "Origin: https://evil.com" -H "Content-Type: application/json" -d '{}'

# DNS rebinding attempt
curl -X POST http://127.0.0.1:8765/ -H "Host: evil.com" -H "Content-Type: application/json" -d '{}'
```

This should be **rejected** with `415`:

```powershell
curl -X POST http://127.0.0.1:8765/ -H "Authorization: Bearer <token>" -H "Content-Type: text/plain" --data '{"jsonrpc":"2.0","id":1,"method":"ping"}'
```

These should **succeed**:

```powershell
curl http://127.0.0.1:8765/ -H "Authorization: Bearer <token>"   # GET probe
curl -X POST http://127.0.0.1:8765/ -H "Authorization: Bearer <token>" -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"ping"}'
```

## What's deliberately deferred

These are reasonable next steps but explicitly out of scope for the initial implementation:

1. **Per-tool input schemas.** Add an `IReadOnlyDictionary<string, JsonElement> InputSchemas` (or per-command descriptor) to `INodeCapability`. The MCP bridge's `HandleToolsList` picks them up automatically. Until then, MCP clients see permissive schemas and the agent has to figure out arg shapes from descriptions and trial-and-error.
2. ~~**Authentication.**~~ Implemented. See [Authentication](#authentication) below.
3. **Streamable HTTP / SSE.** For long-running tools (`screen.record`, future `audio.transcribe`), MCP supports streaming progress. The bridge needs to learn about it and the HTTP server needs to optionally upgrade.
4. **Resource and prompt support.** MCP has `resources/*` and `prompts/*` methods we currently no-op. Notifications, recent activity, channel state could be modeled as MCP resources.
5. **Configurable port.** Move `McpDefaultPort` into `SettingsManager`. Probably also pick a free port at startup if the default is in use, and surface the actual port in the Settings UI.
6. **Setup Wizard step.** Today the Settings Advanced section is the only way to enable MCP. The Setup Wizard could offer it as a one-click option, especially attractive for users who don't run a gateway at all.

## File map

| File | Role |
|---|---|
| `src/OpenClaw.Shared/Mcp/McpToolBridge.cs` | Transport-agnostic JSON-RPC dispatcher. |
| `src/OpenClaw.Shared/SettingsData.cs` | Settings JSON model. Adds `EnableMcpServer`; deprecates `McpOnlyMode`. |
| `src/OpenClaw.Shared/Mcp/McpHttpServer.cs` | `HttpListener`-based loopback HTTP transport. |
| `src/OpenClaw.Tray.WinUI/Services/NodeService.cs` | Owns the capability list. Hosts the MCP server when enabled. |
| `src/OpenClaw.Tray.WinUI/Services/SettingsManager.cs` | In-memory settings model + load/save. Migrates legacy `McpOnlyMode`. |
| `src/OpenClaw.Tray.WinUI/Pages/SettingsPage.xaml(.cs)` | Settings UI surface hosted by `HubWindow`. |
| `src/OpenClaw.Tray.WinUI/App.xaml.cs` | Bootstraps `NodeService` based on the new mode matrix. |
| `tests/OpenClaw.Shared.Tests/McpToolBridgeTests.cs` | Unit tests for the bridge. |

## Quick verification

With the tray running and `EnableMcpServer = true`:

```powershell
# Server is up
curl http://127.0.0.1:8765/ -H "Authorization: Bearer <token>"

# List tools
curl -s -X POST http://127.0.0.1:8765/ `
  -H "Authorization: Bearer <token>" `
  -H "Content-Type: application/json" `
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'

# Take a screenshot of the primary monitor
curl -s -X POST http://127.0.0.1:8765/ `
  -H "Authorization: Bearer <token>" `
  -H "Content-Type: application/json" `
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"screen.snapshot"}}'
```

For a simpler local CLI smoke test, run `winnode --list-tools`; it loads the
same token file automatically. A connection refused on port 8765 means the
tray is not listening. Do not reinstall `winnode`. Start the tray with
`EnableMcpServer` true, set `OPENCLAW_TRAY_DATA_DIR` for both the tray and
`winnode`, and wait until `mcp-token.txt` exists and the port accepts a
connection. `OPENCLAW_SKIP_UPDATE_CHECK=1` skips the startup update check.

For agent-driven validation, use the repo-local skill
`.agents/skills/openclaw-proof-validation/SKILL.md`. MCP/node changes need live
tool discovery plus invocation proof using `winnode` or raw MCP JSON-RPC.

## Adding or changing node commands

Every new Windows node command must remain first-class over local MCP. Register
it in the capability path used by `NodeService`, update
`McpToolBridge.CommandDescriptions`, update
`.agents/skills/winnode/SKILL.md`, and add focused tests. `SkillMdDriftTests`
guards against drift between capabilities, MCP descriptions, and `winnode` docs.

PR proof for a new command should paste `winnode --list-tools` plus the command
invocation, or raw MCP `tools/list` plus `tools/call`; include gateway invoke
output when gateway-mediated behavior changed and a gateway is available.

For Claude Code, drop this into `.mcp.json` at the repo root or `~/.claude.json`:

```json
{
  "mcpServers": {
    "openclaw-tray": {
      "type": "http",
      "url": "http://127.0.0.1:8765/",
      "headers": {
        "Authorization": "Bearer <token>"
      }
    }
  }
}
```

## Publish local MCP tools to a paired Gateway

This optional Windows client uses the existing node connection. It is independent
of the local MCP server described above. No second node or inbound listener is
needed. The Gateway must enable `gateway.nodes.pluginTools.enabled` and permit
`mcp.tools.call.v1`. A new command may require operator approval on the same
device. Review that request before approving it. Never reset pairing to enable it.

1. Choose a trusted, running Streamable HTTP server on IPv4 loopback. Verify the
   port owner and exact tool names locally. Use a scoped bearer token. Only
   allow tools you are comfortable authorizing for the paired Gateway.
2. In Windows PowerShell under the Hub account, create `node-mcp.json` in the
   active node identity directory alongside `device-key-ed25519.json`. Use the
   full node device ID from the node inventory. For a direct connection,
   enter the saved Gateway WebSocket URL. For an SSH tunnel, enter the
   forwarded node URL `ws://localhost:<localPort>` using the tunnel's local
   port (for example, `ws://localhost:18789`). If the local port changes,
   update `gatewayUrl` and restart Hub.
   Replace the sample tool name with an actual read-only
   tool. The example uses a sample endpoint and refuses to replace a file.

```powershell
Add-Type -AssemblyName System.Security
$dir = Read-Host 'Active node identity directory'
$file = Join-Path $dir 'node-mcp.json'
if (!(Test-Path (Join-Path $dir 'device-key-ed25519.json')) -or (Test-Path $file)) {
    throw 'Check the identity directory and existing settings'
}
$url = Read-Host 'Effective node URL (SSH uses ws://localhost:<localPort>)'
$id = Read-Host 'Full node device ID'
$serverPid = Read-Host 'PID of the trusted desktop MCP server'
$owner = Get-Process -Id ([int]$serverPid)
$owner | Select-Object Id, Path, StartTime
if ((Read-Host 'Verified the application, path and start time? Type yes') -ne 'yes') { throw 'Cancelled' }
$token = Read-Host 'MCP bearer token' -AsSecureString
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes([Net.NetworkCredential]::new('', $token).Password)
    $protected = [Security.Cryptography.ProtectedData]::Protect(
        $bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
} finally {
    if ($bytes) { [Array]::Clear($bytes, 0, $bytes.Length) }
    $token.Dispose()
}
@{
    enabled = $true
    gatewayUrl = $url
    deviceId = $id
    nodeHost = @{ mcp = @{ servers = @{
        demo = @{
            url = 'http://127.0.0.1:18412/v1/mcp'
            toolFilter = @{ include = @('status') }
        }
    } } }
    windows = @{
        demo = @{
            processId = $owner.Id
            startedUtcTicks = $owner.StartTime.ToUniversalTime().Ticks
            protectedBearer = [Convert]::ToBase64String($protected)
        }
    }
} | ConvertTo-Json -Depth 10 | Out-File $file -Encoding utf8 -NoClobber
```

3. Restart the Hub to reload the file. Check the same node in the Gateway
   inventory for `mcp.tools.call.v1` and the published tool (here `demo_status`).
   Confirm the agent has permission before making a read-only call.
4. If the command is missing, verify the exact URL, device ID and approvals.
   If a tool is missing, check the server, credential, allowlist and schema,
   then reconnect. Discovery runs on each paired handshake. To disable the
   client, set `enabled` to false and restart the Hub.

The client accepts up to eight named servers and 32 explicit tools each.
Names start with an ASCII letter and use letters, digits, hyphens or underscores.
Server names are at most 31 characters. Published names must be unique and
fit in 64 characters including the separator. Only HTTP on `127.0.0.1` is
supported. Redirects, proxies, URL credentials, query strings and fragments
are disabled. Each call opens a fresh session. Stateful tools are unsupported.
Discovery has a shared 15-second budget. Tool execution has a 120-second
limit and respects earlier node cancellation. Disconnect invalidates the catalog.
Result delivery uses the time left on the node invocation deadline. Without
a deadline, or when reporting a timeout or cancellation, the node waits up
to five seconds to send the reply. If a call times out or the reply is lost
after dispatch, check the server before retrying. The tool may already have
run. A delivered MCP result can contain `isError: true`;
the Gateway receives the result and Windows records the tool failure.

Protect the directory from other writers. DPAPI protects the stored credential
under the current Windows user. Before writing HTTP bytes on each connection,
Hub verifies that the accepted Windows TCP socket belongs to the pinned PID
and process start time. Select the actual server process, not its launcher.
This default authorizes one process lifetime. After a restart, verify its
identity again, update both fields and restart Hub.

To allow restarts of a dedicated application, replace both `processId` and
`startedUtcTicks` in the example with the following fields before saving.
Keep `protectedBearer` unchanged.

```powershell
executablePath = $owner.Path
executableSha256 = (Get-FileHash -LiteralPath $owner.Path -Algorithm SHA256).Hash
```

Only use this option for a trusted standalone executable in a protected local
installation directory. Bind the listener explicitly to `127.0.0.1`, not
`0.0.0.0`. Never pin a shared interpreter, launcher or proxy.
Any instance of that binary under your account at that exact path can receive
the token on the configured port. Hub checks the socket owner, Windows user,
process image path from Windows and on-disk SHA-256 before sending HTTP.
Hub checks the listener before connecting so hashing a large executable
does not consume the server's request timeout. The accepted connection
must still belong to that same live process. Files created or modified
after launch require a fresh process. Keep the installation directory and
its ancestors protected against replacement throughout the process lifetime. A restarted server can
serve the next call without restarting Hub if the tool is still published.
Reconnect for discovery if the server was offline at handshake. Reverify the
binary and update its pin after software updates. The hash does not verify
loaded scripts, extensions or in-memory changes.

HTTP.sys and proxies are unsupported. A pin cannot
protect against compromise of the approved process or Windows account. A local server sees the bearer token and controls its
schema and output. An external MCP server runs with its own permissions.
Hub exec approvals and MXC isolation for `system.run` do not sandbox that
server. Do not allow arbitrary command, proxy or file-access tools. Only the intersection of exact local tool names and the Gateway's effective
catalog is callable. Each invocation republishes the discovered descriptors on the
same connection and requires a fresh effective acknowledgment before contacting
the local server. The catalog send and acknowledgment share a five-second
budget. Empty or missing acknowledgments grant no access. Each fresh
MCP session checks current visibility before dispatch. If the requested tool is
missing, ambiguous or app-only, the node withdraws it until rediscovery on reconnect.
If the Gateway does not confirm withdrawal, its inventory may lag. The node
still denies the tool and resubmits the reduced list on the next valid request.
This uses a subset of Core's nodeHost.mcp.servers syntax. No wildcards,
stdio, custom headers, or arbitrary endpoints are supported.

Only the Gateway can invoke these tools. The local MCP listener omits the command
and rejects direct calls because its clients cannot establish current Gateway
permissions. Tools marked for app-only visibility are excluded even when selected.
