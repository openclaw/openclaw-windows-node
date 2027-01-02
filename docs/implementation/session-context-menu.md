# Workspace chat: sidebar session context menu: implementation summary and proof

Initial implementation: `f51a70a9`. The original measurements below are historical,
not final-head validation.

## Review repairs

The Workspace menu now awaits matching Gateway acceptance for patch/delete rather
than treating a successful socket write as a successful mutation. A captured
operator client and authenticated transport epoch are checked before dispatch
and after responses. Rename cannot retarget a different Gateway while its dialog
is open. Rejections are shown in the Workspace; timeouts explicitly report an
unknown outcome and are not retried automatically.

Existing send-only APIs, including Reset/Compact event consumers, retain their
semantics. Confirmed patch/delete do not emit generic session-action events.
The menu requests a fresh session list after acceptance. Automatic read
acknowledgement uses the confirmed path without action toasts; failures are
recorded in diagnostics and leave authoritative unread state untouched.

Confirmed removal prunes the session from back/forward and remembered chat
destinations. The retained ChatPage explicitly disposes the removed conversation,
cancels pending navigation, and shows a noninteractive selection prompt if there
is no replacement. Normal Home navigation still preserves drafts. The row title
uses the constrained Star column after a fixed status slot, followed by the
hover/focus actions.

Regression coverage includes correlated response acceptance, rejected envelopes
and payloads, timeout/late response, connection changes across dialogs/responses,
history pruning, and real WinUI long-title layout. The opt-in in-memory Gateway
fixture supports held session mutations; ordinary browse fixtures stay read-only.
Real-app tests drive the context menu with Shift+F10, prove that a held response
does not navigate, preserve a draft after rejection, and remove the final
conversation without retaining its composer or creating a new session.

Validation is recorded in the PR with exact commands and source revision.
Synthetic Gateway proof establishes Companion behavior, not live Gateway
compatibility or managed-local credential-resolution timing.

## Archive navigation design

The Workspace sidebar shows active conversations only. Its Archive context-menu
action remains available, but it does not contain an Archived dropdown or fetch
archived rows. Archived conversations are listed under **Settings > Sessions >
Archived**, with an Unarchive action that waits for Gateway acceptance before
refreshing both lists. Restore a conversation there to use its normal chat and
context-menu actions again.

The Settings Sessions page lists archived conversations through its Archived
status filter, using the same paged `sessions.list` roster as active rows
(`SessionsHubController`). Requests bind to the current Gateway connection and
drop results from an older one. The removed Workspace responsibility is marked
closed in the architecture ledger.

The page keeps the last roster visible during refresh and after a failed refresh,
but row-scoped mutations are disabled and rechecked before dispatch until a
current roster is loaded. Empty custom categories remain manageable without
session rows. Owner choices are refreshed when the authenticated self-profile
revision changes, late responses from an older profile refresh are ignored, and
an owner-menu action from an older catalog generation is rejected before the
Gateway call.

The page header uses the shared `PageHero` card: the Sessions title, a one-line
answer derived from the loaded inventory (how many loaded sessions are working,
or loading, failed, unsupported, empty, or no-match states), and the Open in web
and Refresh actions. Disconnected, it names the time of the last loaded
inventory instead of showing stale rows. On Worktrees, the answer names the
active Gateway and the detail counts active and removed worktrees. Current
sessions whose last run failed or timed out carry a **Stopped with an error**
badge in their roster row; the badge tooltip shows the reported error, and the
badge text is part of the row's accessible name. There is no separate attention
section. Archive Undo still reveals its restored session, searching by key if
the current filters exclude it.

The inventory section title follows Current/Archived/All or name search. Its
count is the current client page size
against the loaded server-filtered rows, not the Gateway total. The caption
reports matches among those loaded rows and the effective background, completed,
and unrouted visibility settings. Completed sessions remain visible in Archived
and All regardless of the Current-only completed toggle. Single-session
archive, Undo and confirmed deletion remain native. Appearance editing,
multi-select deletion and deleting all archived sessions are web-only.

Native session expanders stay open independently. Ordinary expansion does not
request scrolling; archive Undo reveals the necessary page
and group. Motion remains owned by the native Expander and Windows animation
preferences, not a custom 220 ms timer. Archive Undo uses the supported,
connection-bound unarchive patch and returns focus to the restored row, unless
navigation or connection changed while it was pending. Its toast stays until
used, dismissed, or replaced by another notice; duplicate names include the
reported channel. Delete does not offer fabricated recovery. The page clears
connection data on disconnect, so it does not invent a last-seen timestamp or
offline working count.

## Scope delivered

Right-click menu on Workspace chat sidebar session rows, mirroring the web chat session menu plus Windows extras. Pin and Archive also appear on hover or keyboard focus. Archive browsing and restoration live in Settings Sessions.

Core parity: Pin/Unpin, Rename, Mark as unread/read, Archive, Fork conversation, Copy > (session key, session ID, as Markdown), Delete.
Windows extras: Reset, Compact, Export transcript (same behavior as the Sessions page).
Settings Archived rows offer Unarchive. Restored rows support the normal Workspace menu.

The status slot follows the [web sidebar](https://github.com/openclaw/openclaw/blob/b48d578d023765ac86fe44d38d65cfac991ad03c/ui/src/components/solid/session-presentation.tsx) at that commit. Every title starts after the same 20-DIP slot and 8-DIP gap, even when the slot is empty. Artwork is drawn at 15 DIPs from the web's 24-unit stroke paths (`Controls/SessionStrokeIcon.cs`) rather than Segoe substitutes:

| State | Slot | Windows brush (web token) |
|---|---|---|
| Pending question for this session | Raised hand; replaces the run ring. An unscoped question does not mark unrelated rows. | `SystemFillColorCautionBrush` (`--warn`) |
| Failed or timed-out last run | Warning triangle | `SystemFillColorCriticalBrush` (`--danger`) |
| Supported named session icon | Its icon | `TextFillColorSecondaryBrush` (`--muted`) |
| Working | Full 14-DIP circle alone, or 24-DIP circle around artwork | `AccentFillColorDefaultBrush` (`--accent`) |
| Unread and not running | 8-DIP dot alone, or corner badge over artwork | `AccentFillColorDefaultBrush` (`--accent`) |

The ring and dot use the Windows accent fill; the NavigationView selection pill uses its own `NavigationViewSelectionIndicatorForeground` brush. A working session shows a complete, static 1.75-DIP circle; it does not spin, so it reads as "open circle" rather than a loading spinner. This follows the product reference for the sidebar rather than the web CSS at the commit above, which draws a faint track with a rotating arc. A circle around artwork overhangs the slot by 2 DIPs through negative margins so the slot does not clip it. A corner badge has a 1.5-DIP ring in the base background brush so it reads as cut out of the artwork. Pinning fills the trailing pin action instead of adding a leading glyph. Archived sessions remain hidden.

A title too long for its space fades out over its last 16 DIPs instead of ending in an ellipsis, like the web's hover-marquee mask (`Helpers/TitleFade.cs`). The fade is a foreground gradient from the row's own text color, so it is drawn only while the title overflows; WinUI maps text foreground brushes in physical pixels, so the gradient is scaled by the display scale and recomputed when it changes. High contrast keeps the system ellipsis.

Not yet shown natively: approval-shield and agent-declared attention, custom SVG or emoji session icons, owner and channel avatars, and background-process runs.

## Web-parity row behavior

The quick-action buttons are collapsed until the pointer is over the row or the
row has keyboard or programmatic focus; a mouse click alone does not keep them
showing after the pointer leaves, matching the web's hover and focus-visible
rule. As on the web with a mouse or keyboard, they are Pin and Archive only,
drawn with the web's 14-DIP artwork; the full menu stays on right-click,
Shift+F10 and the Menu key. They rest faded in `TextFillColorTertiaryBrush`
(`WorkspaceSessionActionButtonStyle`) and brighten through the subtle button's
pointer-over state, like the web's muted actions. Their artwork follows the
button's visual-state foreground. Pin and Unpin update the same keyboard target
in place. When pinning changes the order, the sidebar moves the neighboring
rows without removing the focused row. Read-only connections do not offer these shortcuts. Pin and Archive use the
same shared menu controller and confirmed Gateway mutation path as the context
menu. Archive navigates away only after
Gateway acceptance, then offers a connection-bound Undo in the Workspace
InfoBar; Undo restores the archived row and its pinned flag, not its previous
position or the open conversation. When the row's Archive button is pressed from
the keyboard, focus moves to that Undo button because the focused row is removed.
Archive from the context menu does not move focus to Undo. Focus waits for the
new button to load, so a fast Gateway reply cannot leave focus on the first
navigation item. If the user presses a key other than a modifier such as Ctrl or
Shift, or clicks in the window, before Undo appears, for example during a slow
Gateway reply, focus stays where they moved it.
Removing a row also restores focus held outside the rows,
because NavigationView moves focus to a neighboring row when the row it last saw
focused is removed in the same dispatcher turn that Undo takes focus. A Gateway
connection change or replacement notice invalidates the Undo action. Each Undo
can be used once; a late result cannot dismiss a newer notice. If an earlier Undo fails
after a newer notice appears, its error goes to the in-app Inbox instead. A
timeout means the outcome is unknown. The action buttons have
localized accessible names and tooltips.

Out of scope (unchanged, per plan): Icon & color, Move to group, Assign to, Open in.

## Architecture

| Responsibility | Owner |
|---|---|
| Pure menu entries, patch payloads, fork request | `Presentation/WorkspaceSessionMenu.cs` |
| Flyout population, dialogs, gateway dispatch, read acknowledgement | `Windows/WorkspaceSessionMenuController.cs` |
| Archived session listing and Settings rendering | `Sessions/SessionsHubController.cs` and the Reactor views in `Sessions/` |
| Active sidebar row application and navigation/leave | `Windows/WorkspaceWindow.xaml.cs` |
| Row ordering, archived/agent filtering, titles | `Presentation/WorkspaceProjection.cs` |
| Icon glyph constants | `Helpers/FluentIconCatalog.cs` |
| Sidebar status slot and web stroke artwork | `Controls/WorkspaceSessionIndicator.xaml`, `Controls/SessionStrokeIcon.cs` |
| Ownership ledger | `docs/ARCHITECTURE.md` (new authoritative row; `WorkspaceWindow.xaml.cs` row extended) |

### Shared protocol (`src/OpenClaw.Shared`)

- `SessionInfo`: `Pinned`, `PinnedAt`, `Unread`, `MarkedUnreadAt`, `Archived`.
- `PopulateSessionFromObject` parses `pinned`, `pinnedAt`, `unread`, `markedUnreadAt`, `archived` with authoritative-list reset semantics (mirrors the `thinkingLevel` reset pattern; explicit `TryGetProperty` shape so the drift guard sees each field).
- `SessionPatch`: `Label`, `Pinned`, `Unread`, `Archived`, `ExpectedMarkedUnreadAt` (documented as a guard, excluded from `HasChanges`).
- `SessionCreateRequest`: `Fork`, `ForkFrom`; `BuildSessionCreateParameters` emits `fork`/`forkFrom` only when `Fork` is set.
- Archived rows are read with `ListSessionsPageAsync(new SessionListQuery { Archive = SessionArchiveFilter.Archived })`; `ParseDetachedSessionRows` returns detached rows that never touch live `_sessions` tracking or raise `SessionsUpdated`.
- `SessionTranscriptFormatter.FormatMarkdown(history, title)`: mirrors the web `buildChatMarkdown` (`## User`/`## Assistant`/`## Tool`, ISO-8601 UTC timestamps, blank-message skip, `null` when empty).
- Drift-guard snapshot (`gateway-protocol-snapshot.json`): `sessions.list` response `pinned/pinnedAt/unread/markedUnreadAt/archived`; `sessions.create` `fork`/`forkFrom`; `sessions.patch` `label/pinned/unread/archived/expectedMarkedUnreadAt`; `label` removed from the upstream not-yet-implemented list.

### Tray.WinUI wiring

- `RefreshSidebar` reconciles active rows in place: `SyncSessionItems` keeps one `NavigationViewItem` per session key, refreshes a reused row through `ApplySessionItem` only when its `WorkspaceSession` changed, removes stale rows, and orders rows after `SessionsEmpty` via `WorkspaceItemsSync.Arrange`. The selected container is never destroyed during `SelectionChanged`. Pending question state comes from the current connected `ChatQuestionCoordinator` snapshot and is refreshed on coordinator changes; the window detaches from the coordinator when its provider changes or the window closes. There is no sidebar archive header, archived row cache, or archive-list fetch.
- `CreateSessionItem(session, automationPrefix)` sets the stable AutomationId and delegates to `ApplySessionItem`: fixed leading status slot, title, collapsed hover/focus actions, localized item status (including pin and unread state; always reset so reused rows drop stale status), and per-row context flyout.
- The Settings Sessions page reloads its roster on `sessions.changed`, manual refresh, and reconnect; it clears it on disconnect. Its row menu reuses `WorkspaceSessionMenu` entries so both surfaces behave the same.
- `RenderDestination`: fires `AcknowledgeReadAsync` for unread sessions on navigation (list refresh does not re-trigger it, so "Mark as unread" on the open session persists until re-navigation).
- Session switch is asynchronous: `RenderDestination` commits history, sidebar, `_chat.QueueSession(key)` and selection synchronously, then `QueueChatApply` schedules one Low-priority `ApplyQueuedChat` (coalesced, latest queued key wins) that calls `_chat.Initialize` and `SignalContentReady`. `ChatPage` no longer resolves gateway credentials on the UI thread: the native surface skips resolution entirely; the legacy WebView surface resolves through `ApplyWebViewSurfaceAsync` on the thread pool. The static `s_chatCredentialGate` still serializes overlapping applies and recreated Workspace pages (concurrent `NativeGatewayRuntime.Inspect` calls deny each other); `_surfaceGeneration` drops stale work after a newer apply or unload.
- Session creation split into `CreateAndSelectSessionAsync` shared by `NewSessionAsync` and `ForkSessionAsync`; `LeaveSession(key)` selects the next non-key session or returns to Home; `ShowInfo(message, severity)` added, `ShowError` now sets `InfoBarSeverity.Error` explicitly.
- Strings use all seven locales (`en-us`, `fr-fr`, `nl-nl`, `pt-br`, `zh-cn`, `zh-tw`, `ru-ru`). The quick actions reuse existing localized menu labels and the SessionsHub Undo string. The earlier Workspace strings retain their deferred English parity. No em dashes.

## Plan deviation (contingency applied)

The plan's fallback for `MenuFlyout.Target` was needed: `Target` was not populated for `NavigationViewItem.ContextFlyout`, so the shared-flyout `Opening` handler would have hidden the menu. Implemented `WorkspaceSessionMenuController.CreateFlyout(session)`: per-row `MenuFlyout` with the row captured at creation; population code is shared via `Populate(flyout, session)`. No behavior difference otherwise.

## Historical validation (initial implementation)

| Command | Result |
|---|---|
| `./build.ps1` | All 5 projects succeeded (Shared, Cli, WinNodeCli, SetupEngine, WinUI) |
| `dotnet test ./tests/OpenClaw.Shared.Tests/OpenClaw.Shared.Tests.csproj --no-restore` | 4230 passed, 0 failed, 35 skipped |
| `dotnet test ./tests/OpenClaw.Tray.Tests/OpenClaw.Tray.Tests.csproj --no-restore` | 3899 passed, 2 failed |

The 2 tray failures are `NativeSpeechStackRuntimeTests.TestHost_AppLocalVCRuntime_MeetsOnnxRuntimeFloor` and `TrayBuildOutput_NativeTtsStack_LoadsWithAppLocalVCRuntime`: pre-existing environmental gap (no Visual Studio "C++ Redistributable Update" component on this machine; `OPENCLAW0001` warning fires before every test run and the failure text names the exact fix). Unrelated to this change; they fail identically on the clean tree when the component is absent.

Focused new tests: 22 shared (patch payload allowlist, guard-only patch, label clear-null, fork params, field parse/reset, detached archived rows, FormatMarkdown) + 16 tray (menu gating, archived layout, disconnect gating, session-ID omission, rename/read-ack/fork builders, projection pin ordering, latest-session independence, archived projection).

## Historical real behavior proof (initial sidebar design)

Launched `.\run-app-local.ps1 -NoBuild -Isolated` connected to the developer's live gateway (`ws://127.0.0.1:18789`; isolated log confirmed `sessions.subscribe` and model resolution). Right-click on the "main" session row opened the context menu showing:

- "Last active 2h ago" disabled header
- Pin session, Rename…, Mark as unread: enabled
- Archive session: disabled (main-session protection)
- Fork conversation, Copy > (Copy session key / Copy session ID / Copy as Markdown), Reset session…, Compact session…, Export transcript…: enabled
- Delete…: disabled, red destructive styling

The sidebar rendered the new collapsible "Archived" header below the Sessions list.

Not verified / blocked: full interactive pass of pin/rename/unread/fork/archive/delete flows and disconnected gating was not individually captured via computer-use screenshots; the pure-model tests cover the gating and payload contracts, and the menu itself is proven live above. The web Control UI cross-check of pin state was not captured (would need the web UI running against the same gateway).

### Async session switch proof

The live gateway was not available for this pass (no `ws://127.0.0.1:18789` listener, no gateway in WSL), so the switch was measured against the gateway fixture (`multi-session-browse` scenario, real app, UIA-driven sidebar clicks) with a temporary `[perf] session-switch handler=… ui-idle=…` probe, on the parent commit (before) and on this change (after). Fixture credentials resolve without the managed-loopback `wsl.exe` provenance check, so the fixture does not show the ~530ms `TryComputeChatUrl` cost; it proves ordering, coalescing and correctness.

| Mode | Build | Switches | handler median / max | ui-idle median / max |
|---|---|---|---|---|
| Native | before | 19 | 2.4 / 6.0 ms | 112.4 / 314.3 ms |
| Native | after | 19 | 1.0 / 2.2 ms | 73.3 / 280.6 ms |
| Legacy WebView | before | 16 | 1.15 / 6.1 ms | 26.1 / 382.1 ms |
| Legacy WebView | after | 16 | 1.05 / 2.5 ms | 14.75 / 405.7 ms |

- Native rapid clicks (Main, Long, Empty, Long at 150ms intervals): sidebar and rendered thread (`selectedThreadId`) both ended on `agent:main:fixture-long` and stayed there 1.5s later. Clicking a session then immediately opening Notifications showed Notifications; returning to chat rendered the clicked session.
- Legacy WebView: every switch navigated the WebView with the clicked session's `session=` query; the rapid sequence ended on `agent:main:fixture-empty`, the 4th click. No "Open Connection settings" error and no credential-resolution failure was logged.
- Turning the legacy setting off right after a click mounted the native chat on the clicked session (`agent:main:fixture-long`). The parent commit failed the same step: the native chat did not show the clicked session within 20s.

Not verified / blocked: the live managed-local gateway numbers (598ms baseline `ui-idle`) and the Fork-then-select flow were not re-measured on this machine.
