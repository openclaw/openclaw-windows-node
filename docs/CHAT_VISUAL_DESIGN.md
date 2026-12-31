# Native chat visual system

Workspace's ChatPage uses native Reactor/WinUI controls. This
presentation follows the reading rhythm of the published 2026.9.4 web chat
(source `3a9d69db306cd7f081e06254cb89c4bcc14a7107`) without
replacing Windows chrome, native input, or gateway contracts.
The question dock geometry and working claw motion additionally follow the
October 2026 Control UI at `db2d951fd047a9e6a03b73d41c8e5757506dedf9`.
Running-label animation and message-footer disclosure were rechecked against
Control UI `be1e36290247b257945988fb873cd3ab00cc05fd` on November 8, 2026.
Backplates and accents stay native: WinUI owns the surfaces and Windows supplies
the accent color, rather than the web client's orange/red palette.
This source-derived presentation does not imply pixel-identical macOS text
rasterization, a copied user avatar or the web client's personalized background.

## Shared folder access

Inside the writing surface, shared folder cards sit alongside file cards in
the attachment rail, with an **All chats** scope, a complete overflow list, and
**Grant folder access…**. Cards use the existing file-pill styling with only
a folder icon and name, without permission checkmarks, access labels or
draft-selection colors. Their hover text includes the full path and effective
access, including parent exceptions; accessibility retains those details.
Clicking the card does not open a permissions popover.
**Folders (N)** and its trailing chevron (down when expanded, up when collapsed)
hide or restore only the shared folder cards
and their overflow. The disclosure uses subtly rounded, theme-aware corners
rather than a pill. File and image attachments remain visible. Folders start
expanded; the app-session preference survives rerenders and chat navigation
without saving a setting or editing permissions. X remains the confirmed
global revocation action, never a way to hide a card.
**Manage in Sandbox settings** opens the finer controls. The scope
flyout explains node-wide permissions. Status distinguishes tools off,
checking, failed verification and positively unsupported Windows. Only the
unsupported state describes uncontained compatibility execution.
When tools are off, **Manage in System tools** opens Permissions and focuses
the actual System tools toggle without changing it.
**Grant folder access…** opens the native
Windows folder picker. Selecting a new admissible folder saves Read & write
access for subsequent applicable operations on this Windows node, across chats
and agents using it. Picking or granting access does not change the draft,
attachments or outgoing message. No folder paths or contents are automatically
included when sending. User-typed paths and ordinary slash-command confirmation
behavior remain unchanged. Failed sends retain the existing originating-draft
restoration for text and attachments. Cancel changes neither policy nor draft.
Existing Read-only or No access rules never upgrade implicitly; change them in
Sandbox settings. Inherited access does not create a duplicate grant.
Shared cards reflect the last successfully committed effective-policy snapshot,
including after a failed legacy preset save, independently of message text
and attachments. Denied folders disappear from the shared rail. New conversations
retain shared permissions. There is no separate message-path selection or
per-draft folder context; sending a path never grants access.

The card's X is revealed on hover or keyboard focus and remains available to
touch and accessibility, following the attachment controls. It requests
**Remove folder access?**, not message-context removal. The dialog explains
that removing access affects the folder and all subfolders across all chats
on this node, with **Cancel** focused by default and explicit **Remove access**.
Cancel changes nothing. Only confirmation invokes persisted subtree revocation.
The dialog also notes that running commands, previously accessed content and
prior writes cannot be undone.

The compact **Sandbox updated** text action appears beside the existing Sandbox
shield/checkmark near Attach, only after a persisted policy change. It opens the real Sandbox page with
the affected boundary scrolled into view and its
existing access selector focused. The page retains its original layout and
boundary-only access controls; it adds no duplicate revoke buttons or success
row. Selecting an already-granted folder changes neither policy nor draft and
shows no new policy-change success. Feedback has no timer: it remains in that
composer until a newer policy change supersedes it or the affected setting is
opened. Canceling a picker or confirmation does not dismiss it. Failures remain
visible until a successful change; viewing feedback or hiding folders never
silently clears an error. There is no separate shield or updated row.

The shield's static spectrum outline and the matching folder-card hover or
keyboard-focus outline appear only for verified Available status. Tools off,
checking, unavailable and compatibility states stay neutral and retain their
status explanation. High contrast replaces the spectrum with an opaque system
highlight border. This treatment signals readiness, not proof that a command
has run inside containment.

**Manage in Sandbox settings** uses the same saved policy. More-specific folder
rules take precedence: granting a parent preserves narrower restrictions, shown
as exceptions. The ordinary Settings access selector edits only that boundary.
The confirmed composer X action removes or neutralizes descendant allowing
rules, including explicit child grants. An independent grant is removed without
leaving an unnecessary deny boundary; narrower existing denies remain.
Revoking an inherited child creates a deny exception. Protected and runtime
paths remain restricted independently of saved folder grants.

Sandbox retry refreshes the shared Windows folder/protection context for both
Settings and composers. Superseded captures cannot replace the refreshed context.
The UI uses the execution path's registered Companion package-state protections;
failed inventory resolution leaves folder editing unverified until a successful retry.
An ordinary protected grant can be repaired with **No access**, while runtime,
executor-private, remapping and missing deny-parent guards still apply.

Saved policy is not proof of runtime availability; composer grants require
verified containment readiness, and each node operation retains its existing
admission checks. A failed save changes neither committed access nor draft. Revocation affects
future applicable access, not previously copied content, prior writes, or
already-running commands.

## Geometry and typography

`ChatVisuals` owns the shared geometry. The reading surface is capped at 768
pixels. Transcript prose is inset 16 pixels from the aligned composer edge.
Outer gutters are 12 pixels below 640 pixels and 40 pixels above it. The native
annotated rail overlays only the unused right gutter, leaving transcript and
composer centered on the viewport, including while the rail is focused.
The transcript and rail serve different keyboard tasks. Tab enters a message;
Up and Down move native list focus between messages, and Tab continues to the
focused message's actions. The message's accessible name includes the sender
and full text, including code. A focused streaming reply keeps the text it had
when focused, so speech does not restart with each token. Refocusing reads the
latest text; completion exposes the final reply. The rail uses short previews
for jumping.
The rail represents displayed user and assistant messages, excluding tool,
reasoning and loading rows. Ticks are visible without hover or focus.
Their normal, visible-message and hover/pressed treatments follow the web
position rail at `10285cd35ca7d696957430bbc6c8556f55af79fe`
(`ui/src/styles/chat/message-layout.css`): 8-by-2-pixel rounded ticks use muted
gray at 40% opacity, increasing to full muted gray for messages in the viewport.
Hover and press use the primary text tone, never an accent-colored thumb.
The hovered tick expands to 32 pixels; its three neighbors expand to 24, 16 and
12 pixels. Native semantic brushes preserve light, dark and High Contrast;
High Contrast does not reduce tick opacity. Expansion stays within the unused
gutter, including on narrow windows. Ticks have
10-pixel pitch before the rail reaches the transcript viewport height. The
rail has 8-pixel vertical and 4-pixel horizontal insets. At the viewport cap,
ticks remain equidistant regardless of message height. Long histories sample
messages evenly, retaining the first and last, so rendered ticks have at least
4 logical pixels of clear vertical space after layout rounding. The tick budget
adapts to the rail height and display scale on resize. Hover and pointer
navigation resolve the same sampled message; keyboard navigation still reaches
every message. The rail uses a fixed ordinal range independent of virtualized
transcript height estimates, keeping its native ticks mounted during navigation.
Streaming sender/preview updates retain existing labels when their sampled
identities and row positions are unchanged. Visual updates are coalesced per
rendered frame; unrelated window layout does not rescan the transcript.
Hover previews show sender identity and up to 240 characters in
three lines within 280 pixels, inside a native 12-pixel rounded tooltip.
Click or drag resolves an ordinal position to the current keyed message, not
its approximate pixel offset. Keyboard Up/Down, Home/End and Enter/Space provide
the same destinations. After reading with the wheel or touch, Up/Down starts
from the first visible message rather than an old rail selection. Consecutive
rail keys retain their selection while navigation is pending. Touch previews
use the actual pointer position; native tooltip placement must not shift which
message is previewed. Native message realization retains bounded layout waits,
identity checks and cancellation; it does not force synchronous ItemsView layout.
The avatar is omitted below 960 pixels; at wider sizes its balanced side slots
leave prose centered. Its 36-pixel portrait has a 10-pixel gap to the prose,
matching the pinned web chat's `startup-layout.css`; both side slots reserve
46 pixels, so the portrait moves outward without shifting the reading column.
Accessible sender and footer identity remain. Like the web
transcript, one block of agent rows (assistant text, tool rows, tool groups and
reasoning between user messages, status notices or a change of forwarded sender)
shows one avatar, on its first row even when that row is a tool call, so tool
calls and back-to-back runs such as heartbeats no longer repeat it. Inside a
block, each run owns one actions footer; a run also ends where its recorded
identity changes and at messages that start their own turn (turn boundaries and
independent or background messages). Tool rows and groups keep one grid shape whether or not they
carry the avatar, so they are never rebuilt when it moves.

The writing surface uses a 20-pixel corner radius, 16-pixel editor inset, and a
96-pixel minimum height. Its padding is 16,12,16,8 pixels and the editor-to-toolbar
gap is 8 pixels. The editor retains its 44-pixel minimum height and grows with
multiline input; action targets and text sizes are unchanged. Message surfaces
use 12-pixel corners and code cards use the web's 10-pixel corners.
These are chat surface tokens, not replacements for standard control radii.
General layout spacing is on the 4-pixel grid. The question dock preserves the
upstream 7/9/11/14-pixel option gaps, insets and typography instead.

Prose and composer input share Segoe UI Variable Text at 14 pixels through
`ChatVisuals.BodyFontFamily` and `BodySize`. Prose keeps its 21-pixel line height;
the editor retains native TextBox line metrics. Headings
use 24/20/16 pixels for H1/H2/H3 and below. Top-level blocks follow the web's
`--chat-block-gap`: one uniform 14-pixel gap (`ChatVisuals.MessageBlockGap`),
with zero extra top/bottom block margins, except that a heading after another
block adds 7 pixels for the web's 1.5x heading lead-in. Prose, tight list items
and table cells use the softer web text tone (`ChatProseRichTextStyle`); headings
and bold runs use the strong tone. List markers share the prose ramp, so each
marker sits on its first line's baseline in tight and loose lists, and occupy a
right-aligned 20-pixel column so item text starts 24 pixels in, as on the web.
Bullets use the muted tone and numbers the prose tone. Items are 6 pixels apart
(the web's 0.4em). Quote paragraphs follow the paragraph ramp. Table cells keep
the Markdown control's 14-pixel metrics with a bold header, where the web uses
13 pixels. Thematic breaks are a 1-pixel native divider. Inline code keeps its
surrounding tone on a subtle fill chip; WinUI text highlighters cannot draw the
web chip's border or padding. Bold, inline-code and syntax highlighter brushes
are re-resolved when the element's theme changes.
Text/media stacks use that same gap. The transcript has an 8-pixel lead-in.
Assistant turns use 4-pixel outer spacing without extra body padding. User
bubbles use 16-pixel horizontal and 12-pixel vertical insets, with an 8-pixel
stack gap plus a 2-pixel top margin before their action footer. Their text uses
natural first/last-line font bounds and native automatic line spacing, so extra
leading does not add apparent bottom padding and larger text cannot overlap.
Text stays left-aligned, wrapped
and selectable, with full ascent/descent bounds for accents and fallback fonts.
Tool details
keep 12-pixel horizontal and 8-pixel vertical insets; opened thinking text
aligns with its disclosure title, 24 pixels in.
Related tool labels, details and action footers keep one 4-pixel gap. Comparisons
normalize the released web header separately rather than adding fake app chrome.
Code remains literal and selectable, with native horizontal and vertical
scrolling rather than truncation. The card follows the web `.code-block-wrapper`:
a 1-pixel stroke over the existing native card fill, a header with the lowercase language
(or the localized `code` fallback) and the existing Copy action at 8/8/4/14-pixel
insets, and code 14 pixels from the side and bottom edges. The code body uses
native Consolas at 13 pixels with
18-pixel line height, matching the web's line rhythm while compensating for
Consolas's smaller glyphs relative to the web's 12-pixel monospace face.
The language label uses the same family at 12 pixels. Max-height line stacking
allows larger or fallback glyphs to grow instead of clipping at text scales.
Code text uses the prose tone, with system window text in HC.
`ChatCodeSyntax` classifies common fence languages (TypeScript/JavaScript, JSON,
C#, C-family, Python, PowerShell, shell, YAML, TOML, SQL, CSS and XML/HTML) into
the web's highlight.js roles. `ChatMarkdownPresentation.ApplyCodeSyntax` colors
them with theme-resolved text highlighters over Reactor's single literal run, so
reconcile never rebuilds unchanged code and selection survives re-renders. Colors
refresh on load and theme change and are cleared on unmount, before Reactor pools
the control. Comments use the muted color without italics. Unknown languages,
blocks over 32,000 characters or 4,000 colored spans, and High Contrast stay plain.
Compact thinking text keeps its tighter 8-pixel block and 2-pixel list rhythm.

Chat text sizes are pinned by `ReactorChatLayoutProofTests.FontContract.cs`,
`ReactorMarkdownReadingRampProofTests.cs` and the Worked header assertions in
`ReactorChatLayoutProofTests.WorkAlignment.cs`. The web column is the pinned
`ui/src/styles/chat` CSS at `b896457970bfa1b2cef23ea16f3731ba73436b0c`, which
agrees with the 2026.9.4 and October builds. Reading content follows the web;
chrome keeps the native WinUI ramp.

| Role | Native (px) | Web (px) | Note |
|---|---|---|---|
| Prose, quote, list item | 14/21 | 14/21 | Markers share the first-line baseline |
| User bubble | 14/21 | 14/native | Native font bounds follow text scaling |
| Headings H1, H2, H3 and below | 24/20/16, bold | 1.65, 1.35, 1.15em; H4 to H6 1em | One three-step ramp |
| Code block, language label | Consolas 13/18, 12 | mono 12 | Consolas glyphs are smaller |
| Table cell | 14, bold header | 13, 600 header | Markdown control metrics kept |
| Thinking text, lists, headings | 12/18, secondary | 12, muted | Headings differ by weight only |
| Tool and activity title, inline status, nested label | 13 | 13 | `ChatVisuals.ToolRowFontSize` |
| Tool input and result code | Consolas 12 | mono 11 to 12 | |
| Tool card outcome | 11 | 11 | Section names are accessible labels, not visible headings |
| Row glyph, hover chevron | 14, 12 | 14, 14 | Fluent glyph sizes |
| Footer, hover metadata, status, error | 12/18 | 12; error 13 | Error stays on the status ramp |
| Permission card | 14 title, 12/18 body and decisions, 11 caption | not compared | Native card chrome |

The provider-review card and the subagent pill and list keep stock WinUI
body and caption sizes as native chrome.

Additional shared glyph aliases live in `FluentIconCatalog`: `ChevronDown`
(E70D) and `Stop` (E71A).
Glyphs do not scale with text. Text containers keep native scaling enabled.
Chat uses dedicated `ChatSubmit` (Up, E74A) and `ChatAttach` (Add, E710)
aliases. Other Send glyph aliases are unchanged.

## Theme resources

`Themes/ChatResources.xaml` owns the following semantic aliases in Default
(Dark), Light, and HighContrast. Chat retains native WinUI surfaces and Windows
accent colors. Assistant prose uses primary ink, like user messages; bold and
headings retain stronger weight, while bullets and metadata stay muted. Code
syntax uses the web's highlight.js palette.

| Resource | Source / mapping |
|---|---|
| `ChatCanvasBrush` | Transparent over the original WinUI content layer; system window in HC |
| `ChatComposerBrush`, `ChatCardBrush` | `CardBackgroundFillColorDefault`; system window in HC |
| `ChatSessionDetailsSurfaceBrush` | Opaque `SolidBackgroundFillColorQuarternary`, like the web's popover surface, so a floating Session details card hides the transcript under it; system window in HC |
| `ChatStrokeBrush`, `ChatQuestionCardStrokeBrush` | `ControlStrokeColorDefault`; system window text in HC |
| `ChatTextBrush`, `ChatStrongTextBrush` | `TextFillColorPrimary`; system window text in HC |
| `ChatProseTextBrush` | `TextFillColorPrimary`, so assistant prose reads as strongly as user text; system window text in HC |
| `ChatSecondaryTextBrush` | `TextFillColorSecondary`; system window text in HC |
| `ChatMutedTextBrush` | `TextFillColorTertiary`; system window text in HC |
| `ChatSyntax*Brush` | Web highlight.js keyword, string, number, title, type and attribute colors per theme; comments use the muted/secondary tone; system window text in HC |
| `ChatClawBrush` | Light/dark Windows accent variants; system window text in HC |
| `ChatQuestionOptionBrush`, `ChatQuestionOptionHoverBrush` | Native default/secondary control fills; system window in HC |
| `ChatQuestionSelectedBrush`, `ChatQuestionSelectedStrokeBrush` | Windows accent tint and stroke; system window/highlight in HC |
| `ChatQuestionSubmitStyle` | Native accent fill and text-on-accent brushes, including system HC mappings |
| `ChatUserBrush` | Windows accent at low opacity; full system highlight in HC |
| `ChatUserTextBrush` | Primary text; system highlight text in HC |
| `ChatRichTextStyle` | Native rich-text Foreground binding to `ChatTextBrush`, for headings |
| `ChatProseRichTextStyle` | Native rich-text Foreground binding to `ChatProseTextBrush`, for Markdown prose |
| `ChatSecondaryRichTextStyle` | Native rich-text Foreground binding to `ChatSecondaryTextBrush`, for thinking text |
| `ChatCommandOutputRichTextStyle` | Native rich-text binding to `ChatCommandOutputBrush`, slightly muted command output |
| `ChatCommandOutputBrush` | 82% primary / 18% secondary native text alpha; full system window text in HC |
| `ChatToolActionHoverBrush` | 70% native subtle hover fill; system highlight in HC |
| `ChatToolActionHoverForegroundBrush` | Primary text for hover/focus; system highlight text in HC |
| `ChatCodeTextStyle` | Native code Foreground binding to `ChatSecondaryTextBrush` |
| `ChatSecondaryTextStyle` | Native progress/result TextBlock binding to `ChatSecondaryTextBrush` |
| `ChatMutedTextStyle` | Native TextBlock binding to `ChatMutedTextBrush`, for list bullets |
| `ChatQuestionCardStyle` | Native question Border bindings to card fill and question-specific stroke |
| `ChatCopySuccessBrush` | `SystemFillColorSuccess`; system window text in HC |
| `ChatSandboxOnBrush` | Light/dark system accent variants; system window text in HC |

HC maps surfaces, strokes and text to system window/button/highlight colors.
An HC resource simulation is not evidence that Windows HC mode was enabled.
Progress text and question cards use native style setters rather than copying a
Reactor-resolved brush. This preserves element-local Light/Dark/HC theme lookup
and avoids light-theme colors on a dark question surface.

Window layering follows WinUI Gallery: the Workspace title bar and expanded navigation
pane reveal Mica, while `NavigationViewContentBackground` supplies one content
layer (`LayerFillColorDefaultBrush` in Light/Dark, system window in HC).
The embedded chat canvas is transparent so it neither hides nor doubles that
layer, including disconnected/loading states. The composer and code cards
use the card fill above that content layer.

## Controls and states

Suggested tasks use one floating native card, right-aligned in the chat gutter
immediately above the retained composer, at most 450 DIPs wide with 16-DIP
corners under the Windows default look, a subtle native frame and ThemeShadow
elevation. Under a Gateway theme, task surfaces follow the same live
`ChatVisuals.ThemedCorner` scale as the surrounding chat without remounting
controls or clearing unsent input. The card uses
`ChatTaskCardBrush`, a native elevated layer, not the web accent palette. Gateway
themes project the card, path and prompt brushes to their card, surface and content
colors; Windows default and High Contrast keep their native resource dictionaries.
The path/prompt reader follows the active chat code font across theme changes.
The non-interactive elevation silhouette and backing layer are stable siblings
outside the whole-card clipping viewport. An eight-DIP bottom decoration allowance
is reserved inside the total task budget (and subtracted from the content budget),
so comfortable-mode stack/shadow decoration is not lost to viewport clipping.
Multiple proposals show only the active card, with an offset backing layer,
a quiet `1 / N` position pill and previous/next header buttons. Navigation is
presentation-only and never launches a task or changes the conversation.
There is no separate Suggested tasks heading or persistent Refresh button.
Identity and known-card refresh failures retain compact, explicit retry guidance.

The header pairs a visually uppercase muted 11-DIP suggested-task/repository eyebrow
with 32-DIP icon-only Copy, navigation and allowed Dismiss actions. Repository
casing is preserved in the natural-case accessible name and original Gateway-path
tooltip; visible text uses the app's effective UI-language uppercase (including a resource
language override) to match web CSS text-transform, independent of regional format.
Its repository name is the final path segment. Explicit previous/
next navigation restores keyboard focus once on the target card; later refreshes,
card removal and conversation changes never replay that focus request.
Copy has a check confirmation glyph and the accessible Instructions copied name.
Title and summary remain plain native text; the title is anchored and bounded to
two lines with its full accessible name and title tooltip, without a fixed DIP
height that can clip a scaled second line. The secondary 13-DIP summary has its own
selectable vertical-scroll viewport, capped to a fraction of the card height and
snapped to one through five whole measured native-font line boxes. The summary
scroll region has a localized accessible name, native keyboard scrolling and an
automatic vertical scrollbar with hover/focus affordance. Its mounted owner
remeasures on native text-scale changes and updates overflow Tab eligibility
on content/geometry/extent changes; those subscriptions are removed on unmount.
Runtime OS text-scale interaction remains a separate proof lane, not a claim
made by the short-pane fixtures.
Neither long summaries nor text scaling may consume the disclosure or actions.
Show/Hide instructions occupies an anchored row with a quiet native chevron toggle.
Expanded instructions join a horizontally scrollable monospace path strip to a
selectable, pre-wrapped 11-DIP prompt block, capped at 144 DIPs. A bounded inner
body scroll keeps the header, disclosure and trailing action row visible in short
panes. The production root reserves the intrinsic writing/send surface, including its
bottom inset and welcome top margin, never the
welcome-mode Star allocation. Introductory welcome/placement content
and secondary choices remain in the composer scroller rather than becoming a
self-referential reservation. Task arrival or a task viewport resize brings the
retained writing/send surface into view without changing focus. Loaded positive measurements replace the initial
fallback; later zero-height reversals retract collapsed auxiliary rows. Question,
pending, provider-review and pill rows and the task panel's 20-DIP vertical
margins are reserved separately. The task budget is clamped to the conversation
layout slot and its enclosing viewport, never an Auto-row overflow's enlarged
ActualHeight. The 260-DIP comfortable card budget applies
only when it fits; the overall viewport remains capped at 320 DIPs.

The welcome Auto-content block remains vertically centered when it fits, including
with no suggested task. Its intrinsic writing/send reservation does not use the
Star filler. Composer visibility uses a stable ref-backed callback, not a fresh
panel prop on every timeline render.

The native outer ScrollViewer and inner body ScrollViewer are always present,
with the same card ancestry. A shortage changes scrolling/height and Auto/Star
layout properties only; it does not replace the card or editing controls. The
initial thresholds are 80 DIPs of outer task budget usable and 260 DIPs
comfortable, including the eight-DIP decoration allowance. Four-DIP
hysteresis keeps a usable card until below 76 and restores it at 84; shortage
starts below 256 and returns to comfortable mode at 260. The viewport never
exceeds the actual remaining budget and has no unconditional minimum height.

The complete card is vertically scrollable during usable shortage. GotFocus and
viewport SizeChanged reveal the focused descendant; window-wide LayoutUpdated
must not snap intentional wheel/manual scrolling back to an old focus target.
Below the usable floor no task controls are mounted. Before removing a focused
card, keyboard focus prefers the visible composer input, even if a nearer dock
ancestor contains a collapsed or result-only question panel. The search walks to
the ancestor owning that composer, remembering the nearer question panel. Only
when the composer cannot receive focus does it try an actionable question control,
then a retained composer/chat host fallback. The coordinator subscription and bounded task-ID-keyed unsent
presentation state remain mounted: repository path, cloud profile, open forms,
disclosure and copy feedback survive below-floor disappearance and recovery.
No unsent state is persisted to disk or adopted by a different session/gateway.
The presentation cache is pruned to all-session authoritative snapshot IDs on
accepted renders and notifications. Read-only coordinator metadata fences its
ownership: a presentation revision advances under the coordinator lock on every
profile-identity invalidation and changed-operator restore; each Snapshot read
gets a strictly increasing observation revision under that same lock. The panel
admits, retires state and publishes a notification atomically. Older or duplicate
observation revisions cannot replace or prune the newer presentation, including
when an older hook value reaches Render. No intermediate empty-frame delivery is
required to retire an old operator's same-ID private form.

This is deliberately fail-closed: **any profile-identity invalidation discards
unsent suggested-card input**, including a same-operator name/avatar edit. The
main chat composer draft is not discarded. Unchanged-membership refresh without
an identity revision change and below-floor hiding retain card input. Connection
or presentation revisions clear both unsent drafts and settled mount tokens.
Absent IDs and confirmed starts also retire editable state, with no independent
eviction history or Dictionary-slot ordering. Fresh owners have fresh native
component keys, resetting hooks and cached fields. Settled cards retain only an
opaque owner-scoped mount key, not editable drafts. These UI-observation lifetimes
never change acceptance, dismissal, refresh, frozen attempt/options, retry
identity, protocol payloads or custody semantics.
Real pending-cap proof pins a present whole-card scroller; expanded-question
proof pins task absence and checks the focus handoff and subsequent Tab.
When a fitting summary loses its overflow Tab stop while focused, focus moves
to the disclosure; the next Tab reaches the primary launch action.

The accent-filled primary Start in a new session button is joined to a chevron
button opening a Windows-owned menu: Start in a new session, Start in a new
worktree and Start in this session. Start in cloud is shown only when the existing
accept-modes capability and environment-profile read path are advertised; it
reveals a configured-profile field before dispatch. While any acceptance is pending,
localized accessible Starting feedback replaces launch/edit controls; the frozen
attempt cannot be edited or dispatched again. Enabled launch buttons have no empty
tooltip; disabled launch buttons retain their explicit reason. On the current
connection, a failed cloud-profile catalog read leaves a first launch editable
because no acceptance was dispatched.
A later preflight failure never unlocks an earlier uncertain acceptance.
Non-admin launch controls stay disabled with an explicit native tooltip and explanation. Unknown starts
replace launch choices with a same-task Retry and local Hide, preserving frozen
identity and options. A safe structured repository-required error shows Choose
repository, an editable path, Start in a new worktree and Cancel, not a new
acceptance identity. Dismiss and copy failures use an inline danger notice.
Native Tab order is header actions, summary (when overflowing), disclosure,
primary action, menu trigger;
Enter/Space activation, menu arrow keys, Escape dismissal and in-bounds native
focus outlines are retained. All surfaces bind native theme resources in Light,
Dark and High Contrast. A successful launch refreshes Sessions without selecting
the launched session or replacing the draft.

No cwd override is sent for an initial worktree launch. Only the producer’s
structured TASK_WORKTREE_SOURCE_REQUIRED reply reveals an editable repository
correction, so a displayed path is not automatically reinterpreted on another OS. A successful launch
refreshes Sessions but does not select the new session or replace the draft.
Unconfirmed starts retain their exact task ID and options for explicit retries
on the original connection only. After reconnect, check Sessions or web chat;
neither pending-list presence nor absence can establish an acceptance outcome
or unlock changed options. Hide locally removes only the uncertainty notice,
without an RPC or an outcome claim, including after reconnect. At most 100 IDs
are suppressed in memory; reaching that bound disables
further local hiding rather than evicting and recreating an earlier hidden ID.
Unrelated new IDs remain visible. The chat lifecycle coordinator carries bounded
uncertain receipts and hides across provider replacement for the same registry
Gateway and connection-verified signing device plus users.self profile. A transient
null reconnect does not erase custody. Different targets or verified operators
receive none of the previous private task data. A verified signing device and
users.self profile are explicit native suggested-task prerequisites. If either
is unavailable, imported receipts and fresh launches remain gated; a localized
compatibility/retry notice appears only in the first presented chat for that
provider, not every unrelated empty conversation. Refresh tasks revalidates the
identity and restores same-owner custody only after verification. The identity
read’s deadline bounds send-lock queueing and correlated-reply waiting, removes
expired pending requests and never resets the shared connection. Successful
identity validation is cached for the current authenticated epoch and owner
generation; connection/profile invalidation requires a fresh read and rejects
late older reads. Imported attempts cannot be
retried on a replacement client, even when its numerical epoch matches. A task
that fails local absolute-path validation sends no accept and keeps its options
editable: Windows drive-rooted, UNC share and POSIX-rooted syntax is recognized
without inspecting the local filesystem or guessing the remote OS. This syntax
check rejects clearly relative input, not wrong-platform absolute syntax: a
leading slash is not authoritative Linux evidence because Windows can interpret
it as root-relative. No supported authoritative server-platform handshake fact
is currently consumed. Generic INVALID_REQUEST still cannot prove no side
effects, so a wrong-platform rejection can remain uncertain; Hide locally and
Sessions/web recovery remain available. A later structured repository rejection
cannot erase an earlier uncertain dispatch. Dismissal errors stay on their card
independently of a successful list refresh; refresh errors create no dock in an
unrelated conversation with no known cards. Starting tasks requires granted operator.admin;
dismissal separately requires operator.write (or admin). Native system focus
visuals stay within revealed action bounds at the dock viewport edge. Older Gateways
without the advertised task methods receive no speculative task RPCs; without
the accept-modes capability, cards remain readable/copyable/dismissible but
launch requires an update or web chat.

This is native consumer support, not a promise of native-origin generation.
The installed Gateway 2026.11.8 producer still restricts automatic suggestion
generation to its Control UI, browser Copilot and TUI operator-UI identities,
excluding Windows gateway-client/ui. The Windows capability remains forward
compatible; it does not spoof another client identity or change that producer
policy. A synthetic fixture proves card consumption and launch contracts, not
live provider execution or automatic suggestion generation.

Tool disclosures use compact native Expander headers with a single-line,
ellipsized command, path, query or supplied description. Non-success states
remain visible; accessible names retain the tool and status. Accessible help
retains the bounded preview; rows have no hover tooltip, as on the web.
Expanded details keep the successful completion
label visible and retain multiline commands,
redacted structured arguments and literal output independently of that preview.
Input envelopes retain the existing 64K character budget, individual strings
use the shared safe-display bound, and output uses the 256KiB chat-entry budget.
An oversized input is explicitly unavailable, not silently empty. This is not
unbounded raw-payload disclosure or full-output retrieval beyond those limits.
`filePath` and `notebook_path` retain their live/history aliases. Input and
output have separate stable identities so late input does not replace an
already-open output control.

Native disclosure headers and action targets keep their existing sizing; compact
spacing does not clip header content or shrink hit targets.

Gateway transcript notices render like the web Control UI's system lines instead of plain
dim status text. `ChatNoticePresentation` selects the kind only from typed
Gateway metadata (`openclawDeliveryMirror`, `openclawRunError` and
`internal_system` provenance), never from English text or emoji, and
`ReactorChatNotices` lays it out with native theme resources:

| Notice | Native presentation |
|---|---|
| Skill Workshop `skills-changed` | `SystemLine` with a lightbulb, semibold "Learned", then "· Created/Updated/Archived/Restored `name`" per skill in the code font (176-DIP ellipsis, full name and summary in the tooltip). Undo appears only when the Gateway advertises `skills.workshop.undo` and the connection holds `operator.admin`. Pending shows a spinner and "Undoing…"; success strikes through the names and shows a green "Undone" (sticky per agent and run); failure shows a critical-color retry message. Requests never retry automatically |
| Legacy skill notice | "Learned" line with the saved text below; an empty one is hidden |
| Model fallback | Plain line "Model fallback: from → to" (or "Returned to selected model: from → to") with an optional centered "Reason: …" |
| Internal system context | CPU-glyph line labeled "System", "System · injected context", "System · background task", "System · Gateway restarted" or "Automation". Non-collapsible bodies, including the restart subtitle, are centered under the line. Injected, background and older automation bodies collapse into a disclosure. A short `cron_failure_repair` summary becomes one label ("System · automation recovery: Automation failed."). Plugin steering uses the plugin's name, a compass glyph and the row time. The `restart` sentinel and empty context rows are hidden |
| Run failure | Centered disclosure header between hairlines, titled "Couldn't finish this reply" (or a provider credential or billing title) with a critical status glyph. Expanded, it shows a short lead and a scrollable, selectable code-font error box with Copy. Consecutive identical failures before the next real operator message fold into the latest row with "· N times" |

Each line is centered between two `DividerStrokeColorDefaultBrush` hairlines;
the label column leaves at least 24 DIPs of hairline plus an 8-DIP gap on each
side of the prose width. Notice disclosures share the tool-row expansion store,
so recycled rows never inherit another notice's state and collapse-all closes
them. Compaction uses the same `SystemLine` with a check glyph, "Context compacted"
and measured savings, for example "saved 158.2k tokens (86.8%)". Missing or
inconsistent counts show the title alone. There is no explanatory subtitle or
checkpoint action in the transcript; checkpoints remain available through session actions.

Turn-starting system notices retain the original user-turn boundary for history
and live reconciliation, even though they render as status rows. Injected context
and plugin steering remain within the current turn.

Terminal errors and structured failure notices reconcile by run identity in
either arrival order. A delayed notice never removes another run's error.

Not ported: the web's open-skill link (the web selects the notice's agent in
application state before navigating; an equivalent agent-scoped external
Dashboard route has not been verified), the
run-failure retry, edit, model and report-issue actions, and provider icons in
the fallback line. Skill names stay noninteractive rather than opening the
wrong agent's Workshop.

When the provider pauses or stops the selected session, a warning card sits
above the composer in the reading column, matching the web's
`chat-provider-review` notice: an 18-DIP caution-icon column, 10-DIP gaps,
12/10 insets, 16-DIP corners and a 52-DIP minimum height on the composer fill
and chat stroke. Its semibold title is "Session paused as a precaution" or
"Session stopped as a precaution", followed by the matching secondary-text
explanation. Whether the session can continue comes only from the review's
`CanContinue`; missing findings or continuation text never turn a paused review
into a stopped one. When findings or a continuation message exist, **Review
findings** opens a read-only dialog with the continuation message, web-chat
guidance (when continuation is allowed) and the provider's findings. Clearing the
review, for example on disconnect, also forgets an open dialog so a returning
review never reopens it. The card fades in over 140 ms when it appears. The native card never acknowledges or resumes the run;
continuation remains a web-chat action.

While the parent waits after a confirmed `sessions_yield`, the inline run status
names the known direct child sessions involved in that handoff, including
non-subagent children, with status badges and links where navigation is
available. It follows the pinned
[web subagent-wait projection](https://github.com/openclaw/openclaw/blob/9607124398c5b900b6fffe96d8ca3a08b7a53974/ui/src/pages/chat/chat-subagent-wait.ts)
for attention-first status order, paused, background, running and settled
states. Web also promotes an active Gateway `agentStatus.attention` note;
Windows does not yet project that session field, so its attention-first rows
come from matched pending questions and pending child approvals. A pending
question is projected as **Waiting for your answer** only when its request names
that child's exact session and any supplied agent ID matches. Questions are
session-scoped and can outlive a
transcript turn, so their optional run ID is not compared with the child's
latest-run identity. Rows follow the web's attention-first status order; within
each status, Windows preserves session-created order using the Gateway's
write-once session creation time, then the run start time for older rows, with
session ID as the final fallback. Rows keep stable session-ID child order while
their grid positions, tab indices, and set positions follow visible status
order. This preserves a focused child across status changes; native screen
reader traversal order remains unverified. A local tab-navigation scope and
per-row tab indices keep keyboard traversal in visible order without imposing
those indices on surrounding chat controls.
Waiting-for-answer and waiting-for-approval labels use native accent text;
failures keep the critical brush and other statuses use secondary text.
Background rows say Running in background, matching Web without changing the
separate Subagents tab label. Nested waits are labeled Running, and unknown
ended rows Done, also matching Web. UI Automation set positions expose the
visible order. Native screen-reader traversal remains unverified. A handoff
session link is rendered only while the latest selection and snapshot still
identify the same unarchived direct child. Existing tool-row links remain
limited to direct subagents.

The handoff uses the timestamp on the assistant transcript message containing
the matching yield call, matching the pinned web projection. Timestamps from a
live producer `start` or non-transcript chat frame are provisional until that
transcript timestamp is available; duplicate live starts cannot move it, and a
later start cannot replace transcript timing. Neither path uses a preparatory
tool-input timestamp or local fallback. The roster includes queued or unfinished
direct children and children paused on a yield, including runs that start after
the parent's persisted `EndedAt`; current waits have no upper bound from that
parent timestamp. Other settled children appear only when their `EndedAt` is at
or after the handoff start. This uses the
current Gateway session snapshot, not an exhaustive child query, so the wait
does not advertise a total count. The parent's active-subagent flag establishes
the wait; when it is false, only original direct-child lifecycle facts
classified as yielded or background can establish it, not merely an active or
queued child. Pending question and approval labels do not erase that lifecycle
evidence. A later user message, assistant response or different parent run supersedes the yield even
when the session snapshot still reports waiting. Pending approvals are read from
each child's own timeline and shown in that child's handoff status.
Missing or unmatched run identity, receipt or usable handoff timestamp leaves
the generic waiting message
rather than guessing which children are involved. An inactive timeline ignores
stale usage from a previous run; an active timeline still requires a matching
run identity before naming children.

Windows elapsed time starts at the parent's persisted `EndedAt` and remains
visible even if every listed yielded child is paused without background work,
because the Windows session snapshot is not exhaustive and cannot prove that no
other child is working. Unlike Windows, the pinned web working-indicator
renderer omits elapsed time while `waitingSubagents` is active. Its `pausedOnly`
projection describes the roster but does not control timer visibility. Settled
rows alone do not keep a wait visible after the parent's active-subagent flag
clears. This is display guidance, not a deadline, and Gateway/client clock skew
can affect the duration. The parent's output-token count is not shown while
waiting on children. Question and approval prompts take precedence, and
resuming the parent or disconnecting removes the inline child roster. When a
generic wait has no verified child projection, its elapsed indicator keeps the
parent turn's start time.

The broader child-agent status list opens through the **Subagents** pill above the
composer. The pill appears while any of the selected chat's non-archived direct
subagents in the Gateway's current session snapshot is running, waiting, or
queued, and stays while the Subagents tab is open. Once every subagent has
finished and the tab is closed, it hides; the parent agent reports the results
in the transcript. Like GitHub's status pills,
it shows "Subagents" followed by the total count in secondary text. A spinner
replaces the robot glyph while any subagent is running; the accessible name and
tooltip state the running and finished counts. Its label inherits the button's
state foreground, and the count drops its secondary tint in High Contrast, so
hover and pressed states stay legible. Its border stays neutral while its tab is
selected. Selecting it opens or reselects the
Subagents tab in the shared conversation panel. Subagent spinners run at a
slower rate than the default ring and opt out of its 16-DIP minimum size.

The tab is a status list only. **Running** (working, waiting, or queued) and
**Finished** (done, stopped, failed, or an unknown outcome) sections show counts.
Only a recorded successful run shows the success check; aborted runs show
Stopped, and an unknown or stale status shows a neutral "Finished". Each row has a
robot avatar with a spinner, check, or error badge; the title; status with the
current activity; and elapsed time. Running rows count from the run start and
refresh each second while the tab is selected; settled rows use the recorded
runtime. A new run clears the previous run's start time. Rows are not
interactive and do not load child history. `ChatSubagentPresentation` is the
single status and count owner for the pill and list. Other parent-linked
sessions are not classified as subagents. Disconnect or parent selection closes
the tab.

This version intentionally has no child transcript, separate child
discovery/pagination, descendant tree, Stop, persisted layout, or docking
controls. Its session-list scope is not a claim that every historical child has
been discovered.

The **Files** pill sits beside the Subagents pill in the same row. It appears
once the selected chat's Gateway session file list has files, after a failed
read, or while the
Files tab is open, and shows "Files" with the file count in secondary text,
using the same pill look (`ChatPanelPill`). Selecting it opens or reselects the
Files tab. The tab lists the files the session edited or read, with the
workspace root, the folder and size of each file, and an Edited, Read or
Missing badge; untouched files from the workspace root are not shown or
counted. Selecting a previewable row opens the read-only File tab using the
Gateway's original request path, without normalizing it into another target.
The list comes from the existing
`sessions.files.list` read when the chat is selected or its history is
replaced (for example by a checkpoint restore), after each run ends, and from
the tab's refresh button. An unsupported Gateway or a failed read shows a
status line instead of inventing files, and a failed refresh keeps the last
list. An unsupported Gateway is asked again only by refresh or after
reconnecting. Disconnect or another chat closes the tab, like Subagents.

File targets in read, edit and write tool rows open a separate read-only file
preview tab without toggling the row's disclosure. Only safe workspace-relative
paths are linked; a patch links only one surviving, unmoved file. The preview
uses the Gateway's existing `sessions.files.get` authorization, redacts secrets,
escapes hidden characters and bounds displayed text. Missing, unsupported,
non-text and unavailable reads have distinct states; retry is explicit.
Reopening the same target reads it again. The preview survives history reloads,
but disconnecting or changing chats closes it. The Files list remains separate.

File attachment cards open the same sidebar preview when their name or icon
is selected. Their separate Download button retains the browser-download action.
Attachments use their session-scoped artifact ID and optional agent ID through
`artifacts.download`, never a guessed workspace path derived from the filename.
The existing media client bounds preview downloads to 1 MiB and keeps Gateway
tickets out of presentation code. UTF-8 text is displayed as selectable,
secret-redacted plain text, bounded to 64 KiB of characters. Binary and invalid
UTF-8 content show the existing non-previewable state; unavailable reads offer
an explicit retry. Reopening, cancellation and connection/session retirement
use the same File tab lifecycle as workspace reads.

Plain clicks on chat web links open a matching advertised plugin reader in its
own tab in the shared conversation panel when its detail method is available
and authorized; otherwise they open the page in its own Browser tab. Reader tabs
deduplicate by reader and URL, can be closed individually, and receive only the
requested URL and applicable session context. Their bounded Markdown uses the
existing safe renderer, with raw HTML and images inert. Ctrl, Shift, Alt or
middle-click, or the **Open links in default browser** setting, opens the link externally.
Right-click and Shift+F10 offer **Open in side panel**, **Open in default
browser** and **Copy link**. If the panel cannot accept the open, the click
falls back to the default browser. File previews and attachment downloads keep
their separate routes.

Browser pages share the panel's single tab strip; the Browser body has no tab
strip of its own. Under the strip, one navigation rail matches Web's link
reader: a rounded Back and Forward group, a globe, a borderless address field
that fills the row, and a rounded Reload, **Open in default browser** and
**Copy link** group. Enter navigates; Escape restores the committed address.

While a Browser navigation is pending, its current source drives the address,
copy and external-open controls; a failed navigation restores the prior
committed address. Reader refreshes keep cached content for retryable failures,
but clear it when the Gateway explicitly denies access or identity.

The Browser tab uses a WebView2 profile scoped to the saved Gateway and its
authenticated `users.self` profile. A transient disconnect or identity
revalidation gap keeps existing tabs and their profile key but cancels active
reader requests and disables Browser interactions until profile verification
completes; existing tabs stay mounted. A verified principal change selects a
fresh profile and clears the previous profile when WebView2 still exposes it.
Removed or inactive profiles, including hashed Gateway directories, are pruned
on a later browser initialization when their WebView2 environment is no longer
in use. The Browser supports up to 10 tabs; duplicate URLs reuse a tab, and an
overflow popup offers to open the page in the default browser. It admits only
HTTP(S) navigation, routes user-initiated allowed popups to another panel tab,
blocks downloads and web permissions, and exposes no host objects, web messages
or DevTools. No Gateway credentials are passed to page content. Link previews
on hover are off by default. When enabled, a preview waits 250 ms and uses an
advertised reader preview method or the Gateway's public-page preview method;
unsupported or ineligible links show no preview.
A failed or empty hover preview is not retried while the pointer remains over
that link; leaving the link or changing its preview source permits another attempt.

`ChatConversationPanelState` and `ReactorConversationPanelHost` own the shared
resizing, 440-DIP initial width and compact layout below 652 DIPs. The native
`TabView` keeps its default drag reordering, and the state adopts the dragged
order; unselected tabs show their close button on pointer hover.
Tabs share the strip and stop at 200 DIPs, with ellipsis
and native full-title tooltips. Tabs use compact, fully rounded floating headers
with semantic icons. Selection has a soft neutral fill and primary text, not an
accent outline; inactive tabs are transparent with secondary text. High contrast
uses system highlight colors. The native TabView still owns selection, closing,
drag reordering, horizontal overflow arrows and keyboard interaction.
The strip shares `ChatCanvasBrush` with its parent instead of painting a solid
band over the window tint. Each 32-DIP rounded header sits inside a 40-DIP item
with 4-DIP top/bottom insets and no extra strip padding, keeping both corners
inside the native scrolling viewport, including in the caption row.
The fixed-content slots (Details, Subagents, Dashboard, Files, File and Browser)
replace their own content when reopened. Reader tabs are separate, individually
closable entries in the same strip. Selecting one keeps the Browser host mounted
so its WebView tabs and navigation state survive. If the host is actually
unloaded, it recreates WebView2 instances from each tab's URL and profile and
restores the selected tab; native back/forward history and form state are not
retained. There is no second subagent
split/focus owner. Compact presentation retains the hidden main
conversation and uses the existing composer-visibility guard. The composer and question dock
measure the remaining conversation column, not the full shell.

In the Workspace window, the title bar mirrors the web Control UI's side-panel
controls flush against the caption buttons while chat is shown, and uses tall
caption buttons so both share one row. The active session's existing formatted
title appears at the leading edge, updates on selection and session-name changes,
and is hidden outside chat or without a known session. It uses primary semibold
text, a 200-DIP cap, ellipsis and a full-title tooltip. Expanded panel tabs reserve
the title's measured width as well as the reopen-sidebar button.
The title itself is a non-drag region so its tooltip can receive pointer hover;
the unused caption area remains draggable.
While the panel sits beside or over a
wide conversation and leaves room for tabs beside the title-bar actions, the
panel and its divider extend to the window's top edge:
its tab strip (or launcher title) occupies the caption row, kept clear of the
title-bar actions, and its tab list is registered as a title-bar pass-through
region so it stays clickable while the rest of the row still drags the window.
Expanded with the sidebar closed, the header also leaves the reopen-sidebar
button clear. The panel stays below the title row while an operation or speech
banner shows above chat, so the banner and its close button stay reachable. F6
from an expanded panel restores the split and returns to the conversation.
The **side panel
toggle** (dock-right icon) minimizes a panel shown beside the conversation and
keeps its tabs; selecting it again shows the panel. Opened with no tabs, the
panel shows an **Explore panels** launcher listing Files, Subagents and the
session Dashboard when each can open, and Escape closes it. Pills and other
explicit opens show a minimized panel again; automatic dashboard reveals do not.
While the panel is beside a wide conversation, **Expand** (full-screen icon)
lets it fill the conversation area; the button then restores the split, as does
the toggle. Expand is hidden in the compact layout, where the panel already
fills the area. Closing the last tab or minimizing ends the expansion.

Gateway-truncated tool results keep their typed truncation flag and canonical
saved result-message/session/call identity, separately from invocation input.
When the side-panel reader is available, inline disclosures show up to twelve
output lines. Otherwise they retain all locally available output in the bounded
scroll area, without starting a recovery read; a Gateway-truncated result explains
the missing saved-result/account requirement.
A passive **+N more lines**
label sits inside the card below the output (including any Notes text), before
the outcome footer. It is not clickable or a keyboard stop. Gateway-truncated
previews use **More output available** because the remaining count is unknown.
The existing button at the top of the card opens the side panel.
Opening the side panel automatically reads the saved result when the preview
is Gateway-truncated and the read can be scoped. This uses the existing
authenticated `chat.message.get` contract, not another tool invocation or chat
send. Opening or rendering an inline row does not fetch. The loader rechecks connection, session, reset, history revision
and exact result identity before dispatch and after completion. Collapse,
cancel, disposal and scope replacement retire the view's pending result.
Input and output controls retain their existing keys during hydration.
Automatic reads only run while Details is selected and the panel is shown.
Hiding it or selecting another tab cancels its pending read and retires recovered
text; reopening reads under the current identity. Hidden account revalidation
never starts another read. Changing inline tool visibility does not clear an open
Details reader. Whitespace-only output has neither an output section nor a
remaining-lines label.

Live structured tool results retain the loaded session identity too. When older
history splits an invocation from its result, exact run/call matches reunite the
input with the existing result row without changing its identity, outcome,
recovery locator or active-run state. A Gateway `windowReset` keeps cached
messages visible and exposes the existing history Retry action; an invalidated
cursor is not treated as the end of history.

The shared `ChatToolDetailsProfile` reader guard defaults to unknown/unavailable.
It reuses the authenticated, epoch-bound `users.self` read and existing identity
parser without loading avatars or exposing profile IDs. Every verification
first advances an opaque revision and disables reads; only the same canonical
profile can become available again at that new revision. A different profile
retires details until a new connection. Unknown identity and failed verification
deny reads. Recovery compares the captured profile snapshot before dispatch and
completion, and includes it in cache identity. Thus a same-profile name edit can
recover without accepting a previous revision's cached or pending output.
After reconnect, saved-result reads also wait for history committed on the
current connection; rebinding an old cached row to a new epoch is not admission.

Recovery stays within the 256KiB UTF-8 display budget and requests at most
262,144 characters from the Gateway. A server-retained cap or local UTF-8 cap
remains explicitly **limited**, never complete. Unsupported Gateway versions,
missing or invisible results, oversized responses, mismatched identities and
transport failures have separate visible outcomes. Retry is an explicit action.
The panel reuses `LoadToolOutputAsync`, `ChatToolOutputOperation`, and the same
detail renderer. Recovery uses the canonical saved result's call and message
identity, not the invocation's display identity. These rules follow the
[pinned message-read handler](https://github.com/openclaw/openclaw/blob/b896457970bfa1b2cef23ea16f3731ba73436b0c/src/gateway/server-methods/chat-message-get-handler.ts).

Like the web `coalesceActivityRuns`, tool rows and groups that nothing visible
separates read as one log even across runs, so a burst of heartbeat calls is one
group; recorded nesting still never crosses a run. Two or more such calls render
as one collapsed summary row that counts operations per category in web order,
then supplied blocked and unknown counts, for example
`3 commands · 2 reads · 1 other operation · 1 subagent · 1 blocked`.
Failed and skipped badges belong to individual rows, not either group-header state;
legacy stopped calls retain Interrupted on their row. Raw snake_case
tool names read as titles (`heartbeat_respond` is "Heartbeat Respond"), like the
web `defaultTitle`. A launch counts as a
subagent only when it started one; failed launches and launches that opened
their own session count as other operations. When the Gateway supplies activity,
counts use its command-bearing and hide/suppress facts, correlated by message and
call identity. Complete canonical records replace their prior item, rather than
carrying omitted start fields into a terminal snapshot. Live presentation retains
at most 128 item records per invocation; distinct suppressed items cannot hide a
visible sibling record. Suppression is filtered before call-ID deduplication,
and hiding afterward. Canonical lists do not count unrepresented legacy calls.
Sparse legacy hints do not assert a canonical list or suppress unrelated legacy
siblings. Missing-status canonical records count as unknown except when the
producer marks the call unpaired; sparse hints and authoritative absence do not
replace a known row outcome with unknown. Aggregate unknown accounting is separate
from individual cards, which retain their actual terminal result. Sparse blocked
items keep their blocked label even when the reducer records their error-like end.
Older groups without canonical activity retain the legacy routine-name fallback.
Malformed sidecar records are excluded. A fully hidden summary reads **Raw details**.
Both collapsed and expanded group headers omit failed/skipped counts. Those
badges become visible on individual rows when the group opens. Blocked and unknown
remain visible beside a selected headline too. These hints never change execution
outcome or run admission.
A single call keeps its own step row titled like the web
`ToolRowContent`: `Read SKILL.md`, `Edited`/`Wrote`/`Created`/`Changed` for
mutations (patches name one file or `N files`), `Searched` and `Fetched` with
their target, a shell tool's own title or `$ command` with leading `cd`, `set`,
`export` and `unset` stages removed, and a labeled `sessions_spawn` as its label
with the subagent's state (running, failed, stopped or elapsed time), classified
by the same `ChatSubagentPresentation` as the Subagents pill so both always agree.
Known, unarchived direct-child subagent labels open their session independently
of the row's expand/collapse action. Edit, write and patch rows show live or
successful final `+N -M` line counts when exact facts are available. History
reloads retain result-derived counts; redacted or incomplete input never
supplies guessed counts.
An unknown or stale subagent outcome shows no state rather than a duration. Only
read, search and fetch rows add their dimmed directory or scope, capped at
`ChatVisuals.ToolRowDetailMaxWidth`; long titles trim with an ellipsis. A patch
whose text was cut for display shows its input preview instead of a partial file
summary. Other calls show their input preview. Fields outside the persisted
display arguments come from the redacted tool input. A row's accessible name
includes its displayed title and state. When a supplied title hides a distinct
command, the name also includes the bounded, sanitized command. Grouped tool
headers expose their position among sibling tool calls through UI Automation,
so even identical commands can be distinguished. Card and group disclosures have independent
expansion identities: a group starts collapsed even if its first card was open.
Failed and interrupted steps stay
inside their group, where the step row shows a muted inline `failed` instead of
a trailing status. Calls with provider reviews or input still being prepared
keep their standalone disclosure so the review and live diff stay visible.
Each row shows its category glyph; hovering or focusing the row header swaps
that glyph for an expand chevron, and the built-in Expander chevron is hidden.
Row headers stay borderless in every state (rest, hover, pressed, disabled),
like the web's inline disclosure.
Headers retain a 32-pixel minimum target with vertically centered icons, titles
and inline status; titles and status use the web summary's 13 pixels. The icon
keeps its natural line height inside a 16-pixel-wide
slot, so the category glyph and the hover or focus chevron share the title's
center line instead of sitting at the top of a fixed box. The stock template's
header padding, hidden-chevron margin and content-border insets are removed, so
nested group layers do not drift from the prose edge. Commentary inside
**Worked** uses that same reading column without reserving a second pair of
avatar slots on wide viewports.
A call the Gateway records as wrapping others (`parentToolCallId`, same run)
lists its nested calls first when expanded, then its own input behind a
collapsed **Tool input** disclosure, like the web `groupToolCalls` tree. Links
are never inferred; ambiguous identities and cycles stay top-level. Group
counts use producer activity visibility when supplied. For legacy payloads,
only a visible counted child can replace a completed wrapper. Group headers retain
blocked and unknown counts in both disclosure states; failed and skipped badges
stay on individual rows and become visible when the group opens. Each layer keeps
its own expansion key, so opening a group never opens its first row.

Activity headlines follow the normal-mode policy rechecked against Gateway
2026.11.8 (UI commit `2d4ab292114df2ab9670c91c9b846f701c565bd7`, package
2026.11.11080.0): use only the current run's visible calls, prefer an urgent final step or
last running step, and retain the last completed step while that run stays active.
Only the latest visible current-run activity owns a group headline, including
when that latest activity is a standalone call. Headline visibility filters hidden
and suppressed item records before call-ID deduplication, separately from aggregate
counts. Canonical authority is decided within the current run, so an earlier run
cannot disable the current run's legacy fallback. A visible wrapper owns its nested
steps' headline. Canonical summary (only without status), a labeled subagent,
metadata, then a title supply bounded, redacted, single-line text. A default tool
title is suppressed only when canonical status is present. Generic legacy
row text is a fallback only when no canonical activity was supplied. A running headline
ends in an ellipsis without a separate Running badge and uses its tool glyph
(or terminal for command-bearing activity). Fast step changes dwell for three
seconds; failure, scope changes and same-call status updates apply immediately.
`ChatToolActivityHeadlineState` owns selection and dwell; `ToolActivityCard` owns
the disposable one-shot refresh timer. This is source-derived behavior, not
proof of pixel-identical rendering or complete cross-client transcript parity.

The last transcript row keeps a 70-pixel bottom inset above the composer: the
64-pixel transcript fade plus 6 pixels, as in the web thread padding, so the
settled tail is fully opaque. `ChatTranscriptFade` redirects only the bottom
64-pixel band through a composition alpha mask, not a color overlay, so translucent
Mica shows through. The mask follows a smoothstep curve (flat at both ends) rather
than a linear ramp, whose top edge read as a line across text scrolling under it. The real transcript remains opaque and scrolls normally;
an inner host clips the copied band from its normal rendering. Child replacement,
resize and detach update or release the surface, clip and brushes. High contrast
omits the mask, including when switched on while the window stays open.
While the mask is active, bring-into-view requests inside the transcript, such as
a keyboard selection caret, extend their target by the band so they land fully
readable above it. Pointer drag auto-scroll still starts only once the pointer
leaves the transcript's layout bounds, below the band.
The composer itself keeps a 12-pixel bottom margin, the same distance from the window edge as the Workspace owner footer buttons.
Existing chronological messages, reasoning,
partial-output updates, collapsed-by-default disclosures and explicit group
expansion are unchanged. This is a focused adaptation of the default web tool
row at `b896457970bfa1b2cef23ea16f3731ba73436b0c`, not full transcript parity.
Dashboard sessions (`agent:<agent>:dashboard:<id>`, exactly four segments)
collect completed tools, commentary, and reasoning in a collapsed **Worked**
disclosure above preserved answers. The header reads **Worked for X** (or
**Worked**); expanded, it appends the tool-call count (`Worked for 4s · 3 tool
calls`). Like the
[web work-group summary](https://github.com/openclaw/openclaw/blob/main/ui/src/pages/chat/components/chat-work-group-summary.tsx),
the header has no leading glyph: the label starts at the prose edge and a
trailing chevron appears only while the header is hovered or focused. The
chevron keeps its slot while hidden, so showing it never moves or re-trims the
label. A thin divider sits under the header; once open, the body's own
separator takes its place, so the line is never doubled. Its body reuses the
transcript rows, so tools appear as
their own collapsed group summaries between commentary and reasoning.
The policy follows the
[pinned web turn presentation](https://github.com/openclaw/openclaw/blob/b896457970bfa1b2cef23ea16f3731ba73436b0c/ui/src/pages/chat/chat-turn-presentation.ts).
It is a projection of the native transcript, not a rewritten transcript or a
WebView. Other session types retain their chronological presentation.

The Shared parser retains supplied message and text-signature phases, execution
identity, turn and steer boundaries, forwarding provenance, and automation
identity. Mixed phases remain separate through history replay and live snapshot
reconciliation. Unknown phases remain unknown. For unphased providers only,
the last eligible visible reply is the presentation fallback; this never writes
a phase or execution identity and is never used for send admission.

Live and steered turns stay unfolded. Independent messages and structural rows
bound reordering. Explicit answers, earlier other-run replies, and media remain
visible; trailing failed work stays outside the disclosure. Tool-only turns
retain their result rows. The disclosure key uses the terminal answer, session,
and generation, so older-history prepends do not reset explicit expansion.
Existing native tool controls, literal details, accents, and backplates are reused.

Public `item/preamble` progress appears as commentary in this same disclosure,
not as private reasoning or a second answer. Nonempty start/update drafts stay
hidden until complete. Run/item identity and event sequence protect updates and
empty-item retirement; saved commentary wins over its live copy. Clearing the
accumulated answer preview does not erase keyed progress. This follows the
[installed web preamble contract](https://github.com/openclaw/openclaw/blob/4ffdd2047d192dd65554de3c8c46c0e0197c6e2a/ui/src/pages/chat/tool-stream-preamble.ts)
without changing thinking visibility preferences.

Newly completed work settles with a 200-millisecond fade and 6-pixel rise, and
a changing live tool headline enters over 160 milliseconds with a 3-pixel rise,
matching the web `chat-work-settle-in` and `chat-activity-headline-enter`
keyframes. Reactor owns the fades and the composition visual of these two
elements; `ChatMotion` adds the rises on that visual's Translation. No transcript dimensions, scroll position or focus are animated.
Initial/loading history, history revisions, session changes and generation
resets do not replay completed-work entrances. A stable tool identity prevents
partial-output updates from restarting its headline animation.
Reactor's live reduced-motion hook disables both effects. The existing
working-claw animation remains its own owner.
Disclosure details (tool rows, wrapper rows and their **Tool input**, activity
groups and thinking) render below a header-only native Expander instead of in
its content area, whose height is removed. The stock content slide and two-step
collapse therefore never run; the Expander keeps the header, keyboard,
expand/collapse automation pattern and chevron state. Groups, wrapper rows and
thinking build their details only while they show; a single tool row keeps its
details built (hidden) after the first open, so reopening shows the same output
and any recovered text. Below a header-only Expander the details keep the stock
Expander's minimum width, so a squeezed conversation never measures them
narrower than before. When a user opens one, its height grows from zero to its
natural height (cubic ease-out) while it fades in over 200 ms, then the height
is released so streamed output can still resize it. When a user closes one, the
details stay mounted for 240 ms while their height shrinks to zero (cubic
ease-in-out) and they fade out over 180 ms, then they are removed. The rows
below follow with real layout every frame, so nothing overlaps or jumps.
Details shown at rest, from history or a re-realized row, do not animate.
Without an expansion store (offscreen tests), tool rows keep the stock content.
When a tool-row chevron changes between right and down, it turns into place
over 150 ms; the glyph itself still states the expansion.
Hover-revealed tool and attachment actions keep their immediate show and hide:
Reactor pools buttons, and its pool cannot recycle a control that carries an
app-set implicit transition.

Every other chat motion is render-only and runs on a `ChatMotionHost`, a
transparent content host that Reactor never pools, through the XAML
`Translation`, `Opacity` and `Rotation` properties with implicit transitions.
Glides (a sent prompt's rise, the welcome composer's slide and transcript
reflow) instead start an explicit keyframe animation on the host's
`Translation` in the same UI tick, along the web's ease-out curve
(`cubic-bezier(.16,1,.3,1)`). The first frame that draws the new layout already
shows the glide's start, without a dispatcher turn or an implicit transition's
slow start.
Reactor pools layout controls and buttons: its pool clears transforms on reuse,
which WinUI rejects while an implicit transition is in use, and
`ElementCompositionPreview.GetElementVisual` permanently costs a control those
APIs without Reactor knowing. `ChatMotion` stops motion on unmount. A list child
that is removed must not carry mount or unmount actions in Reactor preview.18,
because the sibling added in the same update is then misplaced; the queue panel
and question cards keep their motion inside a stable wrapper. Windows animation
off skips all of it.
When the reader shows or hides tools or collapses all, the
rows that stay glide from their previous position to their new one over 220 ms
(`ChatTranscriptReflow`, a FLIP on each row's host), compared once per drawn
frame. Layout, scroll offset and focus are already final; only the drawing
catches up, and rows realized by the change appear in place. Rows that the
conversation itself adds, replaces or folds (a reply, a tool row, a run
settling into **Worked**) never move the rows around them: only the new or
changed row animates, with the settle, and tail follow moves the transcript
instantly. Gliding every row on top of tail follow made the whole conversation
look like it was re-entering. Sending a prompt animates only that new row; the
existing transcript and tail-follow scroll remain immediate. Reader-initiated
reflows still glide rows that were already realized, and a row whose slot moves
again mid-glide continues from where it is drawn instead of jumping back.
A pointer press or wheel cancels a reader reflow and restores each row to its
new slot. Disabling Windows animations during a glide also stops it immediately.
A gliding row draws outside its list slot, so the row's `ItemContainer` drops
the template's rounded corner, which would otherwise clip the row to its slot
and hide it mid-glide.
Session switches, history loads and
disclosure toggles never glide: a disclosure's own height reveal already
moves the rows below it, and a glide on top would overlap rows.
A tool row's title or state that changes in place (Editing to Edited, Running
to failed) and a settling group's headline fade in over 150 ms. In a wide
layout, opening, closing, expanding and collapsing the side panel ease its
column's width over 220 ms with a cubic ease-in-out, like the Workspace
sidebar. The moving panel or conversation keeps its resting width at the start
of its column, which clips it, so its content never reflows mid-motion. A
closing panel stays drawn while its column shuts but no longer takes input;
state and focus change at once. Reversing a toggle mid-motion continues from
the drawn width, and resizing the window ends the motion at its resting
layout. With Windows animations off, the panel changes width at once. Over a
narrow conversation the panel instead rises 24 pixels in over
200 ms when it opens, and closing it stays immediate. A tab body that becomes
selected or opens fades in with a 4-pixel rise over 150 ms; closing a tab
stays immediate.
Scroll position, tail follow, streaming text, item heights, dragging the side
panel's divider, theme changes and focus are never animated.

Confirmed `sessions_yield` and asynchronous `github_publish` receipts create
handoff boundaries using the existing tool/run correlation. They do not become
completed-work rollups after resuming. Yield calls show only the public
acknowledgment, never private continuation input; failed, pending, malformed or
mismatched receipts cannot establish a handoff. Typed receipt facts are read
before display truncation, not recovered from rendered JSON.

Native chat has no bubble-mode setting or in-conversation search control.
The non-bubble default maps to the web default, with the bubble gate retained
at the pure projection seam. Global search remains a separate surface and
does not disable completed-work rollups. **Worked for** uses the
Gateway's finite nonnegative `runtimeMs` only when the session and terminal
`lastRunId` match the reply that owns the disclosure. Missing or unmatched
facts and work without one owning reply stay untimed; message timestamps never
fabricate a duration. Unsigned stream replacements clear stale block signatures,
and matching cumulative text prefixes reconcile within their causal/run boundary.
Conflicting unidentified text remains visible rather than being guessed away. Pixel-level parity
requires current-build visible proof in addition to the offscreen control tests.

Supplied assistant `thinking` blocks render as native Markdown inside a
**Thinking** disclosure that starts collapsed. Its header is a tool row with an
always-visible leading chevron (right while closed, down while open) and the
native Expander chevron hidden, like the nested **Tool input** row. The open
choice lives in the tool-row expansion store, so a recycled row never inherits
another thought's state. Like tool rows, the disclosure is keyed by the
collapse-all version, so collapse-all closes thinking and resets its chevron. The 12px title
shimmers only while that thought is the stream's active item. The opened text
aligns with the title and uses the web thinking block's 12/18 secondary tone in
a scroller capped at 240 pixels, and its lists and headings share that ramp. Session
`reasoningLevel` falls back to
`reasoningDefault`: `on` shows saved reasoning and live previews; `stream`
shows previews only; other or absent values hide both. The client default
corresponds to web's enabled Show thinking preference. Settings > **Show
thinking** (`ShowChatThinking`, default on) mirrors web's toggle: turning it
off hides saved reasoning and live previews, but not the run-progress
"Thinking" status. Encrypted/redacted blocks are not
reconstructed. Live `thinking` events require supplied item/run identities and
cumulative text. Exact non-imported publication acknowledges a persisted
receipt; stream mode retains that preview until the run ends. Only the latest
nonempty, receipt-free occurrence can transfer to its matching final reply,
and existing saved thinking wins. Empty tails, resets and terminal outcomes
cannot revive an earlier thought. These rules follow the
[pinned reasoning owner](https://github.com/openclaw/openclaw/blob/b896457970bfa1b2cef23ea16f3731ba73436b0c/ui/src/pages/chat/chat-reasoning.ts),
not assumptions about older installed web builds.

Explicit commentary does not receive a final-answer footer. Waiting,
compaction and retry labels remain visibly present beside elapsed time rather
than existing only in accessibility text. A `run_status` retry with a valid
`retryAt` counts down ("Retrying in Ns") on the existing one-second progress
timer, then falls back to the plain retry label; text, tool or turn events clear
it. Progress reads "Thinking" only while a current-run thought is active: the
Gateway's reasoning end event, a new in-progress tool call or changed text on any
reply row ends it, while a replayed reply snapshot with unchanged text does not.
A saved thought stays streaming until the turn ends, but only the reducer's
active reasoning row shimmers. "Responding" appears only while the
active reply is the newest row, so an earlier reply preamble does not relabel
running tools. The ordinary phase remains accessible but is visually represented
by the claw, followed by compact output tokens and elapsed time (for example,
`5.4k output tokens · 6m 28s`). Exceptional visible statuses retain their label;
approval waits omit elapsed time. The accessible phase remains available even
before timing or token details arrive. When a visible phase changes, the old line rises
one line height and fades out while the new line rises in from below, in 220 ms,
on composition visuals clipped to the row, so layout, focus and the XAML tree do
not move. The leaving line rests hidden between swaps. A phase change during a
swap does not restart it: the leaving line continues out with its original text,
and the arriving line moves on from its current position and opacity
(`this.StartingValue`) with the newest label, so it never snaps back down or
flashes the skipped label. Windows animation off skips the swap, and unmount resets the
composition opacity, translation and clip before Reactor can reuse the controls.
These changes do not alter send
admission, terminal-run classification or the panel's typed detail action.

While history loads, the transcript shows a skeleton
(`ChatTimelineLoadingSkeleton`) whose opacity pulse is disabled by reduced
motion and high contrast. The timeline stops that pulse when it leaves Loading,
even if ItemsView retains the old row without raising Unloaded; delayed row
mounts cannot restart a retired pulse. When history replaces the skeleton, the
transcript fades in over 150 ms instead of swapping in one frame. When history fails after its bounded retries on a
connected Gateway, an empty transcript shows `ChatHistoryUnavailable` and a
nonempty one shows a `ChatHistoryFailedStatus` banner, each with an explicit
`ChatHistoryRetry` action. A failed thread is not reloaded implicitly on each
render; Retry, reconnect or a committed reload clears it.

If `chat.history` reports an `inFlightRun` for a session whose `sessionInfo`
says the run is still active, opening that session adopts it like web's
`applyHistoryRun`: the working state starts at the supplied `startedAt`, the
retained matching run events replay through the live event path, and the
buffered text becomes the streaming tail. Stop aborts that run. A live run,
pending abort, reset or terminal outcome already known to this client wins, and
the run's later live lifecycle end settles it.

Terminal chat events settle their owning run even without visible content.
An assistant's `openclawDisplayContent` overrides its original content, including
an empty array; retirement removes only the owned unsaved preview, not saved
answers or unrelated runs. Completed rows stop streaming while retaining the
separate eligibility needed for a delayed final to repair the same row.
Confirmed error/abort outcomes cannot become successful through a late final.
A yielded parent stops executing without declaring its subagents finished.

An idle session-list row is a recovery hint, not terminal authority: cached
activity updates also publish session rows. The hint requests history through
the existing loader. Recovery requires an explicit idle observation naming the
captured run and session incarnation, with the connection, reset, replacement,
and run-start fences still current. Missing identity leaves the outcome
unresolved instead of inferring success from elapsed time.

### Conversation details panel

Expand a tool card and use its top-right panel-open icon to read its existing
input/output presentation in a native, closable **Tool details** tab. The icon
uses `FluentIconCatalog.OpenPane` (Segoe Fluent OpenPane, E8A0), with
**Open details beside chat** as its localized tooltip and accessible name.
The glyph is 14 pixels, sharing `ChatVisuals.ActionIconSize` with Copy.
The action target remains 28 pixels in a generic card's title header, or 40
pixels for commands and touch-capable devices. The generic header and its
divider live inside the card border, with the supplied tool preview on the left.
A command action overlays the inside top-right corner at 8 pixels from the top
and 6 from the right, with no separate header row. Its first text section
reserves 58 pixels on the right and a 56-pixel minimum height so even short or
output-only commands cannot collide with the 40-pixel target.
Command actions appear on whole-card hover or focus-within and stay visible on
touch-capable devices. Idle icons use secondary text on a transparent,
borderless target; pointer hover and keyboard focus use primary text with 70%
of the native subtle hover fill. HC uses the system highlight/text pair instead.
Clicking the main tool row still expands inline; there is
no additional labeled button beneath its output. This follows the
[web tool-card action](https://github.com/openclaw/openclaw/blob/63db5996914d3f629e8ff5c7f3eff9c02ec9a754/ui/src/pages/chat/components/chat-tool-expanded.solid.tsx#L329-L392)
and its [pointer/focus presentation](https://github.com/openclaw/openclaw/blob/63db5996914d3f629e8ff5c7f3eff9c02ec9a754/ui/src/styles/chat/tool-cards.css#L620-L726).
Opening a
different tool replaces that slot's content, not the conversation or composer.
Reopening the same tool retains its mounted reader. This follows the
[web sidebar slot reuse contract](https://github.com/openclaw/openclaw/blob/8298d434d93bfb4f97bf8f4ed2087b4eca18ac22/ui/src/pages/chat/sidebar-layout.ts#L248-L300),
not the Dashboard's separate document tabs.

The wide layout has a full-height, one-DIP themed separator between the panes,
with the existing draggable, keyboard-resizable handle. The separator does not
intercept pointer input or add a keyboard stop. Both panes use `ChatCanvasStyle`
and `ChatCanvasBrush`: Details has no additional layer tint, so it reveals the
same host background as the conversation in Light and Dark and retains the
system window fill in high contrast. The conversation and window backdrop
remain unchanged. The separator is hidden in compact mode and when Details
closes. Pointer handlers
observe events handled by the native Button, and drag/key deltas begin at the
displayed, viewport-clamped width. Arrow keys resize the focused divider; Home
and End select the current viewport's width limits. In a narrow window,
**Back to conversation** and **Show panel** switch the visible surface without
remounting the composer. Hiding the conversation cancels voice capture through
the existing composer session; later visible projections cannot restart hidden
capture or append its late result. Returning to chat never starts recording
automatically. F6 moves between the conversation and panel; Escape
closes the active panel when focus is inside it, or when it occupies the compact
surface. Focus returns to a usable opening control, or a current conversation
control if the opener was collapsed or virtualized away. The native tab close
control also dismisses it. The panel has one full-height scroll area; the
240-pixel section limit remains only in inline transcript details.

Only current-history identities are retained. Conversation, provider, connection,
timeline generation and history revision changes invalidate the old request.
Disconnected, removed or mismatched content is unavailable rather than a cached
payload. A stronger display name for the same scoped tool does not retire its
view. Details establishes the authenticated profile through the existing
`users.self` read and revalidates it on profile events, bound to the original
connection epoch and signing device. A same-profile name/avatar edit restores
availability without reconnecting. Pending or failed verification hides the
content; actual profile replacement retires it until reconnect because main's
transcript does not yet carry account provenance. An explicit profile event
before the first identity read succeeds also retires Details until reconnect,
even for a same-profile edit: the existing history cannot be qualified without
that baseline. Ordinary bootstrap retries can still establish initial identity.
Superseded reads cannot
restore availability, and failures log only a bounded category.
Each revalidation advances an opaque admission revision. The root checks that
revision against the live profile snapshot before an open action, even before
the next render. A verified same-account refresh can retain the open tab, but
callbacks captured before the refresh are retired. With a verified baseline and
an unretired connection, failed revalidation can retry on another profile or
connection event. An initial read failure has no verified baseline: ordinary
bootstrap retries remain possible, but an explicit profile event retires
Details until reconnect as described above.

This first panel supports only read-only tool details. It is not complete
multi-content sidebar parity. Files requires the session-file RPCs, canonical
source/account admission, draft retention and safe download owners. Canvas and
MCP Apps require their reviewed authenticated content boundary, host lifetime and
permission adapters. None is represented by a placeholder tab or a new RPC here.

Initial transcript tail navigation retains its native layout gate. Entering a
transcript control through keyboard focus cancels pending automatic
navigation just as pointer and keyboard input do. Focus at the tail can retain
follow mode; moving away stops it. No renderer performs its own scroll loop.
The owner observes synchronous `GettingFocus`, including handled events, and
uses the event's requested focus state. A child control can consume `GotFocus`,
and its asynchronous delivery can occur after focus has moved again.
An explicit jump in an already laid-out view drains pending layout work before
dispatch instead of waiting for a future layout-change event.
Programmatic realization focus does not cancel navigation.
Item-target navigation uses the existing `ItemsRepeater.GetOrCreateElement`,
waits for stable rendered row geometry, then dispatches `UIElement.StartBringIntoView`
after rechecking the row index, source identity and navigation generation.
It never calls the synchronous `ItemsView.StartBringItemIntoView` path, whose
recycled-container ancestor loop can hang the released runtime
([upstream fix](https://github.com/microsoft/microsoft-ui-xaml/pull/12320)).
Realization is bounded and is cancelled by input, completion, unload or replacement.
A viewport resize can arm one additional discrete tail request if realizing variable-height
rows moves the extent away from a followed tail. This correction waits for
layout, a rendering boundary, and an idle scroll view. It adjusts the offset to
the current extent without synchronously realizing another item. Initial,
new-message and explicit jump navigation retain index-based brings.
Extent growth can also arm a bounded number of corrections
(`TailReflowCorrection.MaxGrowthCorrections`) per immutable transcript content
revision or viewport resize while following more than one DIP away from the exact
bottom. Rows realized after a resize, for example by a UI Automation scroll to the
end at a new width, keep remeasuring with no new revision, so one credit is not
always enough to reach the true end. Growth seen while a correction still waits
for layout or rendering spends no credit, because that correction reads the
newest extent when it dispatches.
It cannot arm while a disclosure, keyboard reader, or pending reader bring owns
the native anchor, even when the reader remains within the follow threshold.
Typing and tail-visibility rerenders retain that revision. Correction-induced
remeasurement cannot replenish its budget, and reader input clears unused credit.
The correction's absolute target is applied after later layout, so streaming
growth can surface transient views short of the tail before it lands. Until the
correction completes, those views do not end follow; reader input still does.
A correction that is already at the tail does not scroll. One that lands short
re-corrects from the new geometry at most twice per content revision or viewport
resize.
Resizing does not itself start a bring, and this is not a continuous extent-follow loop. A correction does
not start while initial positioning is still pending, so it cannot impose its
follow requirement on that initial request. A reader who has scrolled up is not
pulled back down. Pointer, keyboard, touch, and scrollbar interaction cancel
pending navigation; follow state is then taken from the current position, so a
click or key press at the tail keeps following new replies. The correction
rechecks follow eligibility at dispatch, so a UI Automation scroll-away beyond the
follow threshold, made while no correction is pending and no sent message is
landing, also takes precedence. UI Automation raises no input event, so a
scroll-away made while a correction is still pending or in flight, or while a sent
message is still landing, does not end follow, and the view can return to the
tail (known limitation; the single scroll owner in #2126 is the structural fix).
Session replacement, unload, and disposal fence late callbacks.
Initial landing confirmation waits for the current tail item's native bring to
complete and its layout to settle before retrying; missing events remain bounded.
It schedules retries after the rendering callback returns and fences them against
cancellation or replacement. If rows or the native scroll view disappear during
initial positioning, it rearms when they return. Normal follow cannot interrupt
initial positioning.
If a completed bring needs an offset correction, the current tail row remains
the native anchor at an interior ratio until completion or cancellation.
The anchor callback rechecks the navigation generation, row index and source
identity without realizing another row. This avoids both disabled-anchor layout
cycles and edge anchoring undoing the correction as the virtualized extent changes.
A streaming or send reflow correction pins the current tail row the same way
until it completes. Near the tail, a row can leave the realization window and
fall back to an estimated height that differs from its measured one; without the
pin, that swap could park the view a row short of the bottom and show
**Jump to latest** after a send.
Normal bottom anchoring uses the nearest representable ratio below `1.0`
(`Math.BitDecrement(1.0)`). This selects native content anchoring at the bottom,
not WinUI's special extent-edge mode at exactly `1.0`, which can undo an offset
as variable-height virtualized rows remeasure. The native scrollbar-end proof
uses the same 900/1300-DIP window widths at every display scale; it still requires
the actual final message to be visible without invoking **Jump to latest**.
Streaming follow retains its exact-bottom assertions and the bounded correction
above, not an extent-follow loop. The existing follow threshold is unchanged.
Anchoring differs during the bounded correction and while a reader toggles a disclosure header by pointer, Enter or Space: the
transcript then anchors to the top, with the toggled header itself as the anchor, so the header stays put and its details
grow downward, as on the web, even inside a tall message with later messages below it. Any other reader input or programmatic tail scroll
restores bottom anchoring.
Actual tail visibility is tracked separately from follow eligibility. The
landing predicate uses absolute distance to the current bottom, so an offset
beyond a reduced extent does not count as landed. The wider follow-intent
threshold and the existing correction budget remain unchanged.
**Jump to latest** button stays mounted as an overlay, so showing it does not
shrink the transcript viewport or move the composer.
It is a 32-pixel circular native button with a 16-pixel Fluent down arrow,
not a text banner. Its localized tooltip and accessible name retain
**Jump to latest** or **New messages. Jump to latest** as appropriate. The
decorative glyph is excluded from the accessibility tree and does not scale
with text size; native keyboard focus and activation remain available.
At the tail, the button retains its overlay geometry with zero opacity and
does not accept pointer input, keyboard focus or accessibility navigation.
Like the web scroll-to-bottom button, it fades in while rising into place and
growing, here 16 pixels from 80% scale over 240 ms so the reveal reads at a
glance, and reverses when the reader returns to the tail. Its disabled colors
match its rest colors, so it fades out without first dimming. Windows
animation off shows and hides it immediately.
Tail visibility changes do not collapse a Grid child during native scrolling.

Pending agent questions replace the writing surface visually, not structurally.
The same mounted composer and unsent draft return when the question is collapsed
or resolved. Expanding the dock cancels voice capture and rejects late transcripts
without changing the unsent draft or attachments. Hidden composers cannot start
voice capture, including through host shortcuts. The dock uses a 20-pixel radius, 14-pixel padding, numbered full-width
native radio/checkbox options with descriptions, inline free text, a question
counter, collapse, request navigation, and right-aligned Skip/Submit actions.
One question is shown at a time. Single-choice selection advances, Back preserves
answers, digits 1-9 select outside text inputs, and Ctrl+Enter advances/submits.
Enter within free text inserts a line; radio arrow navigation selects without
advancing. Submission snapshots the current answers at invocation rather than
reusing an earlier render's values. The dock is bounded by `min(58% of viewport height, 576 pixels)` and
scrolls rather than clipping actions. Native automation peers and high-contrast
colors remain in use. The coordinator alone owns answer and cancellation RPCs.
A confirmed answer dismisses the dock without leaving a persistent success row.
A newly asked question card fades in and rises 6 pixels over 160 ms, like the
web question card; paging between pending questions and the composer's hide
and return stay immediate, so focus moves exactly as before.
Pending or unconfirmed questions and cancellation, expiry, and unavailable
feedback retain their existing presentation.

The 18-pixel working claw uses the upstream filled SVG paths, jaw pivot
`(8.6, 11)`, 2.4-second double-snip keyframes and CSS cubic-bezier timing.
All twelve seeded one-shot surprise motions retain their upstream order,
5% selection threshold and 4.8-second delay. `ChatWorkingClawMotion` is the pure
motion table; `NativeWorkingClaw` owns native rendering and its unload cleanup.
The row enters over 200 milliseconds and displays known compact output tokens
before elapsed time, using lowercase `k` and uppercase `M`. The singular token
label is localized separately. Formatting follows JavaScript binary64 rounding,
including rounded thousand-to-million carry and billion suffixes. A sequenced
unavailable usage report clears the current counter without letting an older
report restore it. For a live-observed continuation, the timeline retains at most
64 admitted per-run usage snapshots. The progress projection aggregates only
identity-confirmed successful `sessions_yield` runs behind an observed request
boundary with a positive timestamp; any unexplained run vetoes membership.
Missing member usage stays unknown instead of guessing from session totals.
History replacement preserves the existing timeline lifetime and usage fences.
Historical totals cannot be reconstructed if their usage reports were never
observed. Before tokens arrive, a known session/run pair uses the web's
30-second working-phrase delay and 45-second deterministic cycle, with native
resources in each supported locale. Phase remains in its accessible name without a per-second live-region
announcement. Elapsed units, fallback-model status and incomplete-stream recovery
copy use native localized resources. Shared recovery events carry a stable reason
code so the native mapper does not translate arbitrary Gateway messages.
Completed turns dismiss the working row; observed timing and usage
remain in timeline state, and late usage updates do not bring the row back.
Pending questions or approvals keep their waiting indicator until resolved.
OS reduced motion disables the moving presentation.

Queued submissions leave the textbox and appear in a single compact panel directly
above the composer, separate from the virtualized transcript. `ReactorChatPendingMessages`
owns this presentation; the provider still owns ordering, dispatch, cancellation and promotion.
The panel uses `ChatCardBrush`, `ChatStrokeBrush`, the composer's 20px radius and
the shared reading width and gutters. Rows use native outline list/return and trash icons
at 14px, a 20px native `PersonPicture` (18px at widths <=560px),
selectable 13/18 primary text and an always-visible 32px trash target. The 13,6,4,6
row insets keep the trash center 20px from the right content edge while retaining
the larger native hit target. Column gaps are 8px, or 6px on narrow layouts.
The avatar uses the sidebar's current user image and profile name, with the same
native initials fallback and generic person when no profile is known. It is
decorative to accessibility, leaving the row's message and status unchanged.
These proportions follow the [web queue reference](https://github.com/openclaw/openclaw/blob/fe12d0af7389290693346e816bc345e756168115/ui/src/styles/chat/composer-queue-content.css),
not its queue editing or reordering behavior. Native text
selection and its Copy context action remain available without a separate hover footer.
Attachment chips remain visible, and each row retains its accessible **Pending** or
**Failed** status. Sending disables removal without shifting the action column;
failures keep their error and removal action visible. A native scrolling region caps
the queue at 160px or one third of the viewport height, whichever is smaller, so
larger queues do not displace the composer. Promotion removes the queued row and
shows the provider's normal sent message once. Empty queues remove the panel,
without remounting the composer. The panel fades in over 140 ms when the first
message queues; later rows and removal are immediate. This applies to Workspace's ChatPage.
If acceptance arrives after that run has completed, the conversation owner places
the sent message before its matching live output without reopening the completed
turn or disturbing a newer response. Remaining queued messages can then drain.
See the [pending-message concept](design/reference/concepts/states/pending-chat-message.md).

Chat responses are not read aloud by default. Enabling the Text-to-speech
capability permits playback but does not enable automatic spoken replies.
Settings > Voice > "Read responses aloud" opts in to automatic playback;
manual "Read aloud" remains available independently when the capability is
enabled. Existing saved read-aloud preferences are preserved.

Welcome quick-start suggestions use borderless native buttons with a quiet gray
`ControlAltFillColorSecondaryBrush` backplate and the shared subtle toolbar
hover/pressed resources. Disabled and keyboard-focus states remain native.
Gateway dashboard management lives in a Connection settings card rather than
occupying a row above the chat surface. Settings' Chat rail action opens Workspace
without changing the selected Settings page or discarding the chat draft.

Workspace retains the chosen assistant and existing conversation across a
reconnect to the same Gateway. Clearing a temporary connection cache is not an
agent removal and does not select the Gateway default. Assistant selection and
conversation creation wait for a fresh authoritative roster. A changed Gateway
cannot reuse the previous Gateway's cached roster or remembered selection.
When a current roster actually removes the chosen agent, its explicit-selection
or legacy-default policy applies.

Session summary metadata, such as a health payload's count, path and recent
entries, does not replace the conversation roster. Only a session collection
can remove absent rows; a genuine empty array or legacy empty map still clears
the roster.

An authoritative empty conversation shows **Recent chats** instead of quick-start
suggestions when the active agent has eligible conversations. The list includes
active or token-bearing conversations, excludes the current session, background, archived and channel
sessions, and shows at most five chats by last update (session key breaks ties).
`ChatWelcomePresentation` owns this pure projection. Rows retain native button
focus/hover states and open the original session through the composer controller's
selection handoff, preserving the draft and notifying the host. No message is sent
by opening a recent chat. When none qualify, the upstream welcome suggestions appear.
Recent titles align left and truncate before a trailing last-used timestamp, matching
the web dashboard's row hierarchy. Relative ages use the existing localized time-ago resources;
the tooltip and accessible help expose the full local timestamp. Unknown times stay
empty rather than inventing activity.
A ready compose-only session can show this welcome state even when other sessions
exist; materialized sessions still wait for loaded, settled empty history.

The new-chat block is vertically centered within the content viewport: selected
agent name, new-session guidance, placement controls and composer, then recent
chats or starter prompts. It shares the 768-pixel reading width and responsive
gutters. A native ScrollViewer makes the entire block reachable at short heights
and large text scales. Existing transcripts keep the composer at the bottom.
The composer's parent and input control survive the transition to a transcript.
On that first send the composer's input box slides from its centered welcome
position to the bottom over 260 ms through the composer area's XAML Translation;
focus, caret and flyouts stay on the same control. The input box, not the welcome
block around it, is measured, because the welcome header leaves on the same send.
Like the web chat, only a newly sent prompt enters: its bubble rises 8 pixels
into place over 180 ms and stays fully opaque. Replies, tool calls, live tool
groups, status and permission rows never enter, because a fade or rise would
hide or snap text that is still arriving; a reply's text is visible on its
first frame and streamed text extends the same row in place. The working
indicator ("is thinking") fades in with a 4-pixel rise over 200 ms, like the
web working indicator. Only prompts appended below the newest prompt already
shown enter, so an older page never animates.
The first send from an
authoritatively empty conversation counts as new even though it mounts the
transcript; loaded history, history replacements, recycled rows, the
optimistic prompt's acknowledgement and session switches never animate. The transcript starts from the conversation's measured
width, so its first rows do not shift sideways once its own measurement arrives.
The editor and toolbar keep stable sibling keys when status, recording or
attachment rows appear above them, preserving native input, caret and picker identity.
The selected Gateway agent's `identity.name`, then `name`, then ID supplies the
heading through the placement catalog; a session title is never used as an agent name.
The agent avatar, name and guidance are horizontally centered. The avatar uses the
same `AgentIdentityBadge` image loader, emoji and initials fallback as the Workspace
agent picker, without its adjacent labels. It is 96 pixels, or 64 pixels at viewport
widths of 768 pixels and below. The existing `agents.list` response supplies the
selected agent's image and emoji, with no new request or copied identity.

Welcome guidance, the Recent chats label, and the four starter prompts are
bundled in the app's native `.resw` resources for all six supported languages.
They match the current web welcome copy, but Windows owns its presentation and
updates the strings with the app. No welcome RPC, catalog download, or Gateway
upgrade is required. Clicking a suggestion sends its displayed text through the
normal chat send path. Copy uses the app's startup UI language and the existing
Windows resource fallback, independently of the connected Gateway version.

When the connected Gateway offers Ask OpenClaw, Workspace chat welcomes omit the
**Check system health** starter, because the Ask OpenClaw tab on Home owns setup
and repair. Chat surfaces outside Workspace keep all four prompts. When Ask OpenClaw
hands off to an agent with its hatch draft, Workspace opens that agent's main
chat and prefills the draft only if the same session is still showing and its
composer is empty. Otherwise the draft is skipped and nothing is sent.

The Ask OpenClaw tab renders on this same chat surface: the same timeline
bubbles, assistant avatar, thinking row and composer as an agent chat, with the
OpenClaw identity. Its composer is text only, with no attachments, voice, model
or command controls, and Send stays disabled while a reply is pending. The
helper's questions, wizard steps, hidden-value input and notices render as
cards in the slot above the composer. The composer gives way to them when an
answer must come from a card or a secret, and returns for free text. The tab
shows no welcome starters or Environment and Workspace pickers.

An authoritative empty chat also shows **Environment** and **Workspace** pickers
above the writing surface. They use the same native toolbar chrome and searchable,
single-selection flyouts as the model picker. Labels shrink at narrow widths;
native selection, disabled reasons, keyboard focus, and system theme resources
remain intact, with computer and folder glyphs on the environment/workspace triggers and their
native menu rows. These decorative glyphs use `FluentIconCatalog` and do not replace
the controls' accessible names. The workspace picker offers the agent's default workspace,
registered projects, explicit Git URLs, and Gateway-side folder browsing. It never
interprets a Gateway path as a folder on the Companion machine.

An existing session's current location is not inferred from the agent's default
workspace. Until there is explicit local selection intent, its picker labels show
**Not verified**, with no selected flyout row. Sending without changing a picker
preserves the existing session location. Explicitly choosing even the displayed
default creates placement intent and runs preparation before sending. Genuinely
new compose-only targets may show the agent defaults. Workspace's New Chat action opens a local draft and does not immediately create a
Gateway session. The draft starts with the local environment and selected agent's
default workspace. Environment, workspace, model and reasoning choices stay local
until Send. First send creates/prepares the session, confirms selected options with
the Gateway response, and only then sends the message. Abandoning an unsent draft
creates no Gateway session. Drafts and explicit location choices survive composer
remounts while the same Gateway client remains authoritative; switching Gateways
discards those local identities. Older sessions and explicit forks do not inherit
draft state. Removing a session discards only its conversation draft and fences
its pending pre-dispatch send; selecting it again starts with a fresh draft.
Removing the active session also hides but retains the mounted composer host,
preserving other conversations' drafts. Delayed voice and attachment
completions follow the current local-to-Gateway draft mapping, and failed sends
restore submitted text before any newer follow-up text. If `agents.list` is explicitly unsupported, new chats defer a
Gateway-default `sessions.create` request until Send and use only its confirmed
returned key. This compatibility path does not offer unverified location pickers.
Discovery and preparation failures preserve the draft and attachments.
Native `/new`, `/reset`, and `/compact` commands are rejected locally for an
unmaterialized draft with an explanation; send a first message before using
lifecycle commands so they cannot target a placeholder key or bypass placement.

`ChatPlacementController` owns mounted-host selection, send fencing, and cancellation
scope. Discovery and selection are read-only. On first send, `GatewayChatPlacementClient`
rechecks device availability, applies the workspace to the exact empty session key,
and, for remote hosts, creates a session-owned worktree and requires an active
dispatch acknowledgment before the existing chat send path runs. Preparation
errors remain visible and preserve draft/attachments. Navigation, disconnect,
or disposal fences late results; reconnect preserves explicit selection intent.
Unconfirmed remote placement is not retried or redirected locally. Review that
session in the Gateway before another placement attempt.
Losing empty-session eligibility cancels pending preparation before subsequent RPCs;
already admitted Gateway mutations are drained, not rolled back. Interrupted
preparation shows an explicit uncertainty notice. Each mounted host retains explicit
location intent and in-flight preparation by session across navigation, so returning
cannot silently display Local/default or skip placement preflight after an interruption.
Placement also requires history committed in the current connection generation;
cached transcripts remain visible after reconnect but cannot authorize preparation.
While history is unknown, explicit location intent and the draft are retained.
When an admitted preparation publishes its own new session, that same-key
materialization waits for fresh history rather than cancelling itself. The
existing operation rechecks authority before each subsequent mutation and before
sending. Nonempty history, changed session/connection, or disposal still stop it;
waiting never replays an admitted mutation. Obsolete history-wait notices clear
when current history arrives so location discovery can resume.
If history never becomes current, the wait expires after 120 seconds
(`OPENCLAW_CHAT_MATERIALIZATION_HISTORY_TIMEOUT_MS` overrides that bound),
releases the send operation, and retains the draft and uncertainty warning.
Timeouts and other non-cancellation failures after handing a mutation to the Gateway
preserve the same uncertainty notice as interruption. This is conservative when the
transport cannot distinguish a rejection from a lost response; it does not assert
rollback or duplicate allocation. Read-only discovery failures remain separate and
are no longer displayed once the empty-chat pickers disappear. Native resources
own recovery messages in every supported locale; raw exception details stay in
diagnostics rather than being rendered as untranslated guidance.
Folder selection uses the current successful directory result independently of
an earlier preparation warning. A new browse invalidates the previous directory,
so a failed request cannot leave a stale folder selectable.
A completed `/new` request cannot override a newer session or page navigation;
the successful session remains discoverable without pulling the user back into chat.

Workspace's sidebar owns session selection; the composer has no session picker.
Draft text and attachments belong to their conversation for the lifetime of the
mounted chat host, unless that conversation is removed. Removing any session
discards only its draft; removing the active session also hides the host,
preserving drafts for other conversations. Switching conversations shows that conversation's draft,
initially empty, and returning restores its unsent content. A new chat retains
the same draft when its local identity becomes a Gateway session. Attachment
picker and clipboard results are applied to the conversation active when the
operation began, even if navigation changes before the result is ready. If a
Gateway session already has a separate draft when the local identity is
materialized, the drafts remain separate until the first message is accepted.
Promotion then merges any remaining local follow-up text and attachments into
the Gateway draft, preserving its existing content and attachments. Voice
transcripts are applied to the conversation where recording began.
Once Send is admitted locally, the submitted text and attachments leave the
editor before any new-chat preparation and without waiting for the Gateway
acknowledgement. This is a local presentation change, not confirmation of
delivery. Lifecycle commands leave the editor only after they succeed. Text
typed before the editor clears is kept; when it extends the submitted text, only
the submitted prefix is removed. If the text was otherwise edited, it remains
intact to avoid discarding the user's changes. A failed, refused or uncertain
send, including failed new-chat preparation, restores its submitted
text before any newer follow-up text, separated by a newline, and restores only
submitted attachments still present at dispatch, ahead of later additions,
always in the originating conversation. The attempted message also remains
visible in its failed queue row. Cancelled lifecycle commands retain the
original input. Legacy WebChat mode keeps
the native composer mounted while any
conversation has a draft or a send is active.
The footer has a leading Attach ("+") action followed by the Node Sandbox shield,
one model-name picker, and quiet secondary actions beside the primary
Send/Stop action. Every control stays
in one bottom row: model text shrinks rather than moving the picker above
the actions. Its single flyout contains both the model list and the reasoning
section, and the trigger's accessible name and tooltip retain the current model
and reasoning value. Attach, model, Node Sandbox, voice and Send remain reachable in narrow
layouts through actual-width observation rather than a compact-window mode.
The [Node Sandbox icon](design/reference/concepts/states/node-sandbox.md) beside
Attach in the leading group uses the Windows accent and a centered check when the latest SDK probe
supports containment and a plain gray shield otherwise. It opens a compact native flyout with
On, Compatibility, Unavailable, Checking, or Tools off status and a Sandbox
settings action, not a toggle. Compatibility warns about approved uncontained
execution on positively unsupported Windows. Failed/uncertain probes never imply
compatibility; the runner independently admits each command. This does not describe
Gateway tools or per-command results. Status and system-tools setting changes
refresh the mounted native composer without replacing drafts or attachments.
The model trigger has a transparent idle background and the same
4-pixel interaction corners as the other toolbar controls. The shared toolbar
resource overrides survive resizing without
replacing native hover, pressed, disabled or keyboard-focus behavior. Picker anchor
capture preserves existing target mount callbacks.
There is no composer overflow menu. Voice preferences remain available in
Settings > Voice, where "Read responses aloud" controls the same shared
speaker mute state. Native focus, hover and disabled states remain.
The composer exposes localized keyboard help: Enter sends, Shift+Enter adds a
line. Its placeholder follows element-theme and system contrast changes, and its
local brush is cleared on unmount before Reactor can reuse the TextBox.

The trailing controls are ordered model picker, context ring, Voice, then
Send/Stop, with an equal 4-pixel gap between every adjacent button. The model
picker caret sits 2 pixels below its centered position without shifting the label
or changing the hit target. The composer context ring follows the web composer's `ContextNotice`. A 16px
progress ring sits in a 32px toolbar target immediately after the model picker:
a 2.5px track at 22% of `ChatSecondaryTextBrush` and a round-capped fill that
sweeps clockwise from twelve o'clock. The fill uses the secondary tone below 85%,
`SystemFillColorCautionBrush` from 85% and `SystemFillColorCriticalBrush` from 95%.
Its accessible name is the localized session context summary. Activating it opens a
300px native flyout (14px padding) with an uppercase 11px bold "Context window"
label, a 13px semibold "used / limit · percent" value, a 5px rounded bar, a divider,
an uppercase "Latest run tokens" label and 12px Input/Output values from the
same measurement as the context value (an unavailable-value placeholder when
absent, and a literal zero for measured zero output). If message metadata supplies
the context snapshot, stale session-list counters never fill its missing fields.
Without message usage, the whole session measurement is used. Header and counter
columns wrap and grow vertically for translated or enlarged text. The value-equal
indicator component keeps its arc geometry when only the draft changes.
Below the latest-run values, a divider heads a "Tokens per second" section: one 12px
line with the current rate, the mean (μ) and the 95th percentile (p95) over recent
model calls in this session, with `~` marking the live characters-per-token estimate
while a turn streams and the unavailable-value placeholder before the first sample.
It subscribes to the provider's throughput notifications, so a streamed reply updates
the open popover without re-rendering the transcript.
The web popover's cost
and plan-usage sections need Gateway data this client does not receive, so they are
omitted. The ring is hidden when the context window size is unknown. There is no
separate throughput or context strip below the composer; throughput lives in this
popover.

The context ring shows the latest assistant request measurement, not
the sum of overlapping requests. Newer session snapshots may lower that value,
including after compaction, but require an explicit positive total. A missing
total does not make input/output billing counters authoritative because they
may omit cached context. Cached seeding retains its existing fallback behavior.
Undated duplicates preserve the known measurement timestamp only when their
effective usage fields are unchanged, so matching older history cannot rewind
the ring. Changed undated usage does not inherit a measurement timestamp.

The effort gauge in the reasoning section is an explicitly requested exception to the font-icon
convention: `ChatEffortGauge` renders the published web SVG geometry with native
WinUI paths and an ellipse, not a font approximation or WebView. It preserves the
24-unit viewbox, 16-pixel display size, 2-unit round strokes, dial opacity and
needle rotation from -120 to +120 degrees according to the advertised stop index.
Off and unanchored values use the minimum angle. An advertised inherited default
may inform the gauge without becoming a persisted override. The icon remains
decorative; the section retains its textual heading and current value.
The source is pinned to 2026.9.4 and credited in `THIRD_PARTY_NOTICES.md`.

`ChatReasoningPicker` retires menu callbacks and dismisses its native menu on
host disposal using component effect cleanup. Reactor host disposal does not
guarantee element `OnUnmount` callbacks.

The model picker uses the standard native flyout presenter and an `AutoSuggestBox`
above one grouped, single-selection `ListView`. Native list-item templates own
hover, pressed, selected, selected-hover, disabled and keyboard-focus visuals.
Because WinUI's built-in checkmark is for multiselection, the model template's
inline accent check binds directly to its native container's `IsSelected`;
there is no separate selection state or custom row interaction template.
Provider headers omit the native divider so only the Effort separator remains.
Model labels use normal body typography,
metadata uses captions, and provider group headers use semibold secondary captions.
`NativeChatModelPicker` owns that native content through Reactor's generated
control-wrapper API; `ChatModelPicker` owns its flyout lifetime. Highlighting a
row does not change the model until activation. Search submission commits only
a single unambiguous selectable result; otherwise it moves focus into the list.
Unrelated composer rerenders preserve list navigation, and reopening restores
the configured selection. The list has a bounded native scroll viewport.

The combined flyout keeps top-end placement and a bounded scrolling content
region. Model, usage and effort flyouts share `DesktopAcrylicBackdrop` and the
native `LayerOnAcrylicFillColorDefaultBrush` resource, not a second in-app acrylic
fill over the desktop backdrop. The shared `ChatVisuals.StylePicker` opts ordinary
flyouts into windowed hosting with `ShouldConstrainToRootBounds=false`: WinUI
does not connect a system backdrop for root-constrained popups. Menu flyouts
are already windowed by default. Windows owns transparency settings, fallback
and high-contrast rendering. `ChatModelPicker` composes the existing model list and inline
`ChatReasoningPicker`; neither owner duplicates controller or metadata logic.
The flyout is capped at 354 pixels wide, with an 8-pixel search inset and
native rows that reproduce the account menu's `MenuFlyoutItem` geometry: a
28-pixel hover pill 4 pixels from the flyout edge, text 11 pixels inside it, and
`ControlCornerRadius` corners. Model rows are
`ListViewItem`s, so search, grouping and virtualization stay native. WinUI draws
a `ListViewItem` pill 4,2 inside the item bounds, so each row has no margin and
15,6,15,7 padding (that inset plus the stock 11,4,11,5 padding). Each row has a
28-pixel check slot (12-pixel check glyph) before a Body title and a Caption
description in secondary text; provider headings and the No matching models
caption share the rows' 15-pixel text edge,
including when the catalog is empty.
A stock-spaced separator (1 pixel above and below) precedes the Effort row, which
is a 4-pixel-inset button with the same 28-pixel pill. Its label and current value use
native Body typography; the current value is muted and right-aligned before
the far-right chevron.
The gauge occupies the same 28-pixel leading slot as the check, with a 12-pixel
gap before the aligned model and Effort labels. The Effort button keeps its native
1-pixel border inside the stock 11-pixel horizontal content inset. Activating
it opens an unmodified stock `MenuFlyout` with default `ToggleMenuFlyoutItem`
templates and the shared acrylic fill,
containing only advertised choices, with the effective current option checked.
The usage details flyout uses Body for its labels and values, Caption for the
speed statistics, and the same 15-pixel text inset.
There is no slider, Default/reset action or provider
settings link. Neither opening the flyout nor its initial value writes a
setting. A Fast-mode switch is not displayed because that
workflow is not implemented by this composer. No decorative nonfunctional
web-only controls are added.
Native virtualization, scroll navigation and list lifetime remain with the
existing timeline and scroll-controller owners. The visual refresh does not
replace their navigation algorithm.
Pending attachments use a bounded, wrapping rail of compact pills, matching the
GitHub Copilot app: at least 28 pixels tall (growing with Windows text scaling
rather than clipping) with fully rounded ends, `ChatAttachmentChipBrush`
(SubtleFillColorSecondary) and no visible border outside high contrast, where
`ChatAttachmentChipStrokeBrush` outlines the pill. Each pill shows a 14-pixel
Document glyph and the 12-pixel SemiBold file name, sizes to that name up to 216
pixels (never wider than the rail's row) and sits 6 pixels from its neighbors. Its
24-pixel removal target is named for the file ("Remove attachment {name}"), stays in
layout and in keyboard and UI Automation order, and is visible on hover, keyboard
focus or touch-capable devices; pointer focus alone does not reveal it.
Pills are keyed to their attachment; removing one moves focus to the next file's
removal target, else the previous file's, else the editor when no files remain.
Raster image attachments render instead as 56-pixel square tiles, the web composer's
thumbnail size (12-pixel corners,
`ChatStrokeBrush` outline, cropped to fill) on their own wrapping row above the
file pills, like the GitHub Copilot app. Their removal target is the same named
24-pixel button drawn as an opaque `ChatAttachmentBadgeBrush` disc over the
tile's top-right corner. Images that do not decode, and SVG, stay file pills.
Focus order follows the visual order: tiles first, then pills.
Pills wrap onto new rows and grow the composer; past 136 pixels (four rows at
default text size; fewer when text is scaled), plus one tile row when images are
attached, the rail scrolls vertically,
keeping a trailing gutter for the overlaid scroll bar, so many files cannot push
the transcript off screen. The rail also leaves room for focus visuals.
Video-specific previews are not invented by the native file rail.

On history reload, message-wide structured user attachments appear on the first
nonempty text part only, not again on later text parts from that same message.
A textual media envelope retains precedence and prevents a later structured
fallback from repeating its chips. Matching cached captions preserve internal
line breaks and restore local filenames; already-flattened legacy captions
fall back to Gateway filenames. Reloaded descriptors do not restore image bytes.

The model flyout searches and groups only the existing catalog. Provider,
context and availability descriptions use `ChatModelLabels`. Provider headings
use the published web display names (for example, `github-copilot` becomes
`GitHub`), with a readable fallback for unknown IDs. Search accepts either the
display name or the original ID; grouping and wire identities keep the original ID.
The picker contains concrete catalog models only, with no Default/reset action.
An inherited model is shown by name when advertised, otherwise the trigger says
"Model". Opening or filtering the picker never changes the existing override.
Controller authorization remains unchanged for model and effort selections.
No custom-ID, favorites, Fast, temperature or other gateway-backed setting is
invented.
Unknown nonempty thinking levels remain visible verbatim and do not check
an unrelated option. Reasoning choices come only from advertised session metadata, compatible
session defaults, or an exact provider/model catalog entry with no runtime conflict,
in that order. The first profile owns the choices, including explicit empty lists.
Structured IDs, labels and order are preserved; legacy `thinkingOptions` use
the gateway's public alias normalization. A `reasoning` boolean alone cannot
infer choices or veto an advertised mandatory profile.
Repeated profiles compare by their ordered options and default, not immutable-array
storage identity, so unchanged session/default/catalog metadata does not invalidate
the composer. Unknown and explicitly empty profiles remain distinct.

An unsent new chat uses the chosen model's catalog entry. Until a model is chosen,
Effort stays disabled because the default model's choices are not known. Choosing a
different model clears the draft's effort. The shared model list describes only the
Gateway's default agent, so Effort also stays disabled in new chats for other agents.

Without advertised choices the current value remains visible and the Effort
row is disabled. With no override, the menu checks the advertised default and
the gauge reflects its position without persisting an override. Unknown explicit
overrides are not replaced by an inherited default. Focus, opening and dismissal
never commit a change; activating an advertised option submits its concrete ID.
The controller's separate clear operation still sends explicit JSON null, but
the composer picker does not expose a reset action.
An authoritative session-list row that omits `thinkingLevel` clears the cached
override, while sparse activity events preserve it. Prepared profile metadata
may survive transient omissions only for the same identity and scope, and is
invalidated on a new connection. Model changes never replay the old override.
Model/reasoning controls remain available during an active response. Changes
require a connected state with no queued or sending follow-up;
the controller rechecks it for stale open-menu actions. Session browsing is not
disabled solely because the gateway is offline.
Context descriptions avoid repeating the group name.
The repository has a product brand mark but no
reusable provider-brand catalog, so providers retain accurate text rather than
invented logos.

The Web 9.4 retained-catalog warning/retry surface is deferred: the current chat
snapshot exposes model choices but no model-refresh failure state or explicit
refresh operation. Adding that surface requires a separate provider contract,
not view-owned network I/O.

Message and code Copy buttons use the same content/identity-fenced feedback
owner. A confirmed clipboard write shows a checkmark, announces Copied, and
resets after two seconds. Known clipboard access failures are logged and show
Copy failed instead. Repeated clicks restart the reset; content changes and
unmount cancel stale timers. Legacy `ClipboardHelper.CopyText` callers keep
their existing throwing behavior.
Code-copy automation IDs use `ChatCopy_code_<instance>` with a per-mount suffix,
so even identical snippets are independently addressable. The suffix survives
feedback and content rerenders, but is not a persistent conversation identifier.
Automation should discover the button in its code frame before retaining its ID.
Message-copy IDs remain based on the existing row identity.

Attachment, queue, recording, loading, thinking and error presentations use the
same resources and bounded layouts. Markdown sanitization, disabled HTML,
inert images, list measurement, timeline keys and scroll-follow remain with
their existing owners.

Assistant Markdown text, code and table blocks are individually selectable with
native WinUI text selection. Reactor preview.18's `MarkdownTextSelection` is
not used as an interim mitigation while upstream fixes and matched long-chat
typing and streaming latency/frame-time proof are pending.
This does not provide cross-block selection or click-out deselection parity.
Restore those behaviors in a separate downstream change only after the fixed
Reactor package is released and selection parity and performance are verified.
The whole-message and code Copy buttons keep their own clipboard and feedback
paths.

Assistant Markdown accepts balanced, block-level `<details>` wrappers with a
nonempty `<summary>` as an OpenClaw extension. The summary may follow the
opening tag on the same line or the next nonblank line; `<details open>` starts
expanded. The app recognizes these wrappers only outside Markdown code, quotes,
lists and table cells. Unsupported attributes, empty or incomplete summaries,
and unbalanced wrappers remain inert Markdown text. The extension supports
nested disclosures to a maximum depth of 16 and summary text up to 4096
characters. A native `Expander` renders each accepted disclosure, and its body
uses the existing Markdown typography, list, table, quote, code and copy
presentation. HTML in summary text is not executed; body links and images keep
the existing sanitization policy.

Assistant links follow the web chat's anchor policy: Markdown links, bare
`http(s)://` and `www.` URLs become native WinUI hyperlinks in the Windows
accent color without an underline. Plain clicks route through the side-panel
link reader/browser policy; modifier-clicks, middle-clicks and the external-
browser setting use the default browser. Right-click a web link, or focus it
and press Shift+F10, to choose the side panel, default browser or copy its
address rather than its display text. File previews and downloads keep their
separate actions. Inline
code keeps its monospace run. A text highlighter uses the
`ControlFillColorSecondary` color for the chat element's theme, even when it
differs from the app theme; a Gateway theme paints that chip with its `InlineCode`
color for the chat's own mode. High Contrast keeps system styling.
A rounded, bordered chip like the web needs a Reactor inline-code hook. Only
absolute http/https destinations survive sanitization (Reactor additionally
admits only http/https/mailto); any other scheme, relative path or image stays
inert text. Expanded tool details put input above output or error text in one
thin-bordered, transparent card. A full-width one-pixel `ChatStrokeBrush` divider
separates input and output only when both exist; there are no visible section
headings. Localized Tool input, Tool output and Tool error names remain on the
scroll regions for screen readers. Each section retains selectable monospace
text, 12,8 padding and its 240-pixel scroll cap. Input uses primary text with
theme-bound syntax accents for explicit PowerShell tools, commands prefixed
with PowerShell/pwsh, and JSON arguments. Unrecognized languages remain literal
primary text rather than being guessed from the client OS. Generic output and
errors use normal primary ink. Command output uses `ChatCommandOutputBrush`,
an 82% primary / 18% secondary blend of native text alpha, not secondary ink or
reduced element opacity. Fluent primary and secondary text share RGB within
each theme, so the brush uses the primary theme color with derived opacity:
`(0.82*228 + 0.18*158)/228` in Light and
`(0.82*255 + 0.18*197)/255` in Dark. HC uses full system window text.
This maps the web's hierarchy onto native Fluent colors, not its literal
palette. Reused rich-text controls clear local foreground, opacity and Markdown
highlighters before applying the appropriate style. The failed outcome
remains explicit. ColorCode.Core parses only the already-sanitized display
input, with a bounded regex match deadline. A timeout is logged and leaves the
complete literal text visible. Syntax runs retain native selection and theme
changes without reinterpreting markup or executing code.
A settled call shows its outcome (**Completed** or **failed**)
right-aligned under a divider. Tool rows have no hover tooltip. While work is
active, the running tool title, running group headline and active **Thinking**
label use the web's `text-shimmer`: a brighter band sweeps
across the text in 0.9 seconds, repeating every 1.3 seconds. Activity titles and
their dimmed details use quieter 12px text. The gradient's endpoints stay fixed to the
label; its three interior stops move only between offsets 0 and 1 while the
two edge stops retain readable base ink. Do not animate the text brush's
`RelativeTransform`: on the tested native runtime that faded unrelated text
and backgrounds in a rectangular shared rendering region, despite their XAML
opacity remaining 1. `InteractiveWork_DoesNotFadeCompletedMessagePixels`
checks real-window pixels before, during and after a synthetic tool run;
offscreen control-property assertions alone do not catch that failure.
The gradient uses the native secondary ink as its base and the primary ink for
the brighter flare, in both Light and Dark, so the band reads as the same
subtle highlight on quiet secondary text. The color stops retain at least
4.5:1 contrast against the tested light and dark backdrops. Windows animation off or high
contrast keeps static text, matching the web's reduced-motion and forced-colors
gates. Ink is resolved through the native primary and secondary text styles on the actual
label, with its current tree and Light/Dark override. Loaded and theme-change
callbacks refresh the gradient from that native value. Copying a brush color
directly out of application resources is not a substitute for native theme
resolution.
`ChatVisuals.WithTextShimmer` stops the storyboard and restores the original
foreground on Reactor unmount, before a text control can be pooled for another
message or footer. `ToolCallCardRenderer` additionally cleans its Expander's
header slot, which Reactor preview.16 omits from native unmount traversal.
Native `Unloaded` remains a second cleanup boundary.
Completed tool labels, sender metadata, timestamps and copy/read-aloud glyphs
never inherit the running animation. The working claw retains its own motion;
its output-token count and ticking elapsed-time text stay static. The claw and
clock row remain fully opaque, including entrance and timer updates. Entrance
motion uses transforms only and does not restart on every clock tick.

On desktop, sent user and assistant message footers reveal metadata and actions
only while their own message is hovered or contains keyboard focus, including
individual messages inside expanded Worked groups. Focusing a group header or
a sibling message does not reveal other footers. They keep their
measured space while hidden, so revealing a timestamp or Copy does not move the
next message. The whole footer fades in and out over 160 ms using a native
opacity transition; Windows animations off makes disclosure immediate. Hidden
footers stop accepting pointer input as soon as fade-out begins.
`NativeChatMessageFooter` hosts the transition outside Reactor's generic
layout-control pool, preventing retired fades from affecting recycled rows.
Footers show sender identity and the recorded message time, not model names
or token/context usage. User footers keep their timestamp beside Copy.
These details do not depend on the tool-call display setting. Existing Copy
and read-aloud actions remain; Reply and emoji reactions are not added.
In the main transcript only a run's final answer (its last
non-commentary assistant message) owns the footer, as in the web run frame, and
a run still generating has no footer yet (waiting for subagents or an answer
does not count). A merged tool group that spans runs still ends each earlier run,
and only the run holding a streaming message or running tool waits for its
footer; earlier paragraphs interleaved with tool
calls reserve no footer space. A message being read aloud keeps its Stop action
until playback ends. Metadata and action glyphs share a vertical center, with Copy
retaining its 32-pixel hit target. A failed queued message keeps its recovery
actions visible; an active read-aloud operation keeps its Stop action visible. Commentary has
no final-answer footer. Code-block Copy remains a separate, static header
control, as in the web reference. Tool disclosure glyphs continue to switch
to a chevron on hover or focus, independently of running state.
These rules follow the pinned web
[running-label gradient](https://github.com/openclaw/openclaw/blob/be1e36290247b257945988fb873cd3ab00cc05fd/ui/src/styles/base.css#L1276-L1310)
and [message-footer disclosure](https://github.com/openclaw/openclaw/blob/be1e36290247b257945988fb873cd3ab00cc05fd/ui/src/styles/chat/grouped.css).

The web's GitHub mark and issue/pull-request chips need a custom link renderer
and remain a follow-up.

### Session details card

The title bar's **Details** toggle opens a **Session details** card at the
conversation's right edge. It is separate from the **Tool details** tab in the
conversation side panel. The toggle sits before the side-panel controls and
uses **Details** as its tooltip and accessible name. While a side panel is open
beside the conversation, the toggle stays over the conversation instead of the
panel: `WorkspaceTitleRow` right-aligns it with the card's 13-DIP inset at the
conversation's edge and moves its title-bar hit target with it, following the
panel as it opens, closes or resizes, like the web toggle in the conversation
header. Its 16-pixel icon is a
filled rendering of the web glyph. `ChatTitleBarToggleStyle` draws the hover,
pressed and checked fill as a 28-DIP square with an 8-pixel corner radius
inside the 40-DIP target, like the web's 28-pixel header controls, using the
chat hover and selected-tab brushes. The toggle shows only while chat is shown,
the side panel does not cover the conversation, and, as on the web, the session
has known details: a repository or branch on the chat thread,
or a loaded section with something to show. That means people besides the
viewer, nonzero diff counts, subagents (including live ones the roster has not
listed yet), running processes, outputs or a dashboard, a task progress card or
its denial, or automations or their denial. A side panel that covers the
conversation hides the card and the toggle but keeps the reader's choice.

A conversation area at least 1141 DIPs wide (768 + 2 × 30 + 313) docks the card
by default in a trailing 313-DIP column ending 8 DIPs above the bottom, and the
toggle hides and shows it. A narrower conversation floats the card only after
an explicit open: it is raised with a `ThemeShadow` and, except on the welcome
screen, ends 8 DIPs above the chat footer: the composer and any questions,
queued messages, provider review or panel pills stacked above it. The web card
likewise ends above its chat footer, which holds the composer, questions and
queue; the web shows activity pills only on mobile. Both placements start 8
DIPs below the title-bar row or the conversation top, whichever is further
down, so the card never covers its toggle. The web measures from its
conversation bounds because its toggle sits in the conversation header. The
card is 300 DIPs wide,
or the conversation width minus 21 DIPs when that is smaller, and sits 13 DIPs
from the right edge, with an 8-pixel corner radius, opaque
`ChatSessionDetailsSurfaceBrush` fill and a 1-pixel `ChatStrokeBrush` border.
Docked and floating cards share this surface, as on the web. Selecting another session restarts automatic
placement. Leaving chat forgets an explicit open but keeps a dismissal.

An outside press closes only a floating card. Escape closes a floating card,
or a docked card that holds focus, after the focused control has had a chance
to handle the key, then moves focus to the toggle. The card enters with a
150-DIP slide and fade over 280 ms on its first opening in a mounted chat
(unless the first measurement is narrow), after a pointer toggle, and when
details arrive for a card that is waiting for them. Keyboard toggles and later
automatic openings appear in place. Pointer toggles, outside presses and Escape
close it with a slide and fade to the right over 280 ms; the docked column
remains reserved until the motion completes. With Windows animations off, both
opening and closing are immediate.

The card lists People, Environment, Subagents, Processes, Outputs, Task
progress and Automations, separated by 1-pixel `DividerStrokeColorDefaultBrush`
dividers. People, Outputs and Task progress start collapsed; the others start
expanded. Each header is a level-2 heading button named "Show {0}" or
"Hide {0}" with the section title. It has a 13-point SemiBold title, an
optional "·" and count, and a 12-pixel chevron while the section is collapsed,
hovered or keyboard-focused. A collapsed header shows a short summary.
Expansion and show-all choices are kept for each session and section.

| Section | Rows and limits | Notes |
|---|---|---|
| People | Three avatars, or two and "+N", with name tooltips. Expanded: identified people, with the owner marked **Owner**; then "{0} more participants" for unlisted ones; then text rows, owner last, for an owner or creator named without an identity | Hidden when only the viewing user is listed. With no unlisted participants, help text reads "People: {0}." and a collapsed header counts more than three identified people |
| Environment | Repository and branch rows. Diff counts, "+N" in the success color and "−N" in the critical color, follow the branch row, or a **Changes** row when there is no branch | Hidden without a repository, branch or changes. As on the web, an execution node is not shown, because it cannot tell the Gateway host from another computer, and counts appear only when a finished diff has additions or deletions and no unavailable reason. A computing, timed-out or failed diff read shows no message and keeps the last counts. The collapsed summary shows the branch |
| Subagents | Working, queued, then finished. Up to five individual rows; above five, one summary row opens the list. It shows up to four 20-DIP avatars, overlapping by 6 DIPs with a 1-DIP surface ring and no badge, then up to two status counts. Selecting an individual row opens that subagent. Running labels shimmer; individual avatars carry a spinner or check badge, and started rows show elapsed time | Summary "1 subagent running" or "{0} subagents running". "Some subagents may not be shown." only after a read confirms the roster is incomplete. Hidden with no subagents |
| Processes | Running processes only. Three rows, then "Show {0} more". Help text "Started: …" | "The process list is incomplete." when truncated. Hidden when none run |
| Outputs | Dashboard, when the session has one, followed by assistant artifacts. Four total rows, then **View all**. Selecting the dashboard opens its panel; selecting an artifact opens its preview | "More outputs may be available." when another page exists |
| Task progress | Runtime status, safe Markdown, then steps with a check, spinner or muted pending icon, announced as Completed, In progress, Paused or Pending. An active or input-pending run keeps an in-progress step live; otherwise a saved in-progress step is paused | Collapsed by default with a step-count summary. Refresh and clear actions require advertised Gateway methods and operator write scope; clear uses the card revision |
| Automations | This session's automations. Ten rows, then **Show more**. Paused jobs show a pause icon and failing ones a critical dot; trailing text is **Needs attention**, **Paused**, **Running** or the schedule, without its time zone as on the web. Help text "Next run: …" | "The automation list is incomplete." when partial |

Row text truncates with an ellipsis. Trailing text, such as a schedule or
elapsed time, takes at most 147 DIPs, the web's 55% of a full-width row, so it
cannot hide the row's name.

Unsupported and empty sections are hidden. A first-load section is also hidden
until it has content; sections with retained content keep showing it while
refreshing. People, Environment, Subagents, Processes and Outputs show their
rows or nothing, never a load error. As on the web's desktop card, Task
progress shows its card, or a polite live note "You don't have permission to
view this." when access is denied. Only Automations shows "Loading…", "You
don't have permission to view this.", "This information is unavailable." or
"Couldn't load this information.", plus "The automation list is incomplete."
when the list is partial. Its unavailable and failed states add **Try again**,
which re-reads only Automations.

The node, repository and branch come from the selected chat thread.
`ChatSessionDetailsReader` loads the rest while the conversation is shown and
the card is wanted, while the shared Subagents tab is presented, or while the
session's environment is not yet known. It calls `sessions.describe`, pages
`sessions.list` for subagents spawned by the
session (keeping only the direct, non-archived subagents that
`ChatSubagentPresentation.IsDirectSubagent` admits, the same rule as the pill
and tab, so other spawned sessions are never counted), `sessions.diff` for uncommitted changes, `sessions.processes.list`,
`artifacts.list` for assistant outputs, `progressCard.get` and `cron.list`
filtered to the session and its binding agent, without filtering by the
automation's execution owner. Scheduler inventory and matching session
`cron-binding` events invalidate Automations. Each read needs an advertised method and an
operator read, write or admin scope; task progress also needs board progress
access. Section loads are read-only; explicit progress refresh and clear actions
use advertised Gateway methods and the required scope/revision guards. At most four reads run at once,
each limited to 15 seconds within a 30-second budget, and sections still
loading at the deadline become unavailable. Results are fenced by thread,
session, reset generation, connection and profile revision. While reads are
active, session-list, progress-card and cron events coalesce and reload only
the affected section after the active read completes. As on the web, a diff
that the Gateway reports as computing is polled every 500 ms: each read polls
up to five times, then the Diff section is read again. The last counts stay
until a finished result arrives, and a failed diff read stays silent until the
next read, such as when the card reopens.
A `sessions.processes.changed` event for the session, matched by agent-scoped
key, invalidates Processes only. Because the Gateway may drop that event,
Processes are also re-read one minute after each read while those conditions hold,
including a read cut off by the 30-second budget
(`OPENCLAW_SESSION_DETAILS_PROCESS_REFRESH_MS`, at least 250 ms, overrides the
interval). As on the web, a failed re-read keeps the last rows, while a denial
or missing method clears them and stops polling until another read. A response
for a different session ID clears the rows.

`ChatDashboardBinding` separately probes the session board to expose the
Dashboard output row. Automatic reveal still follows the panel's passive
reveal and dismissal rules.

These rules follow the pinned web
[card geometry](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-geometry.ts#L10-L14),
[card top](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-geometry.ts#L133-L137),
[floating bottom](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-geometry.ts#L140-L160),
[chat footer](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/chat-view.tsx#L649-L679),
[mobile-only activity pills](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/chat-view.tsx#L167-L171),
[toggle and dismissal](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details.tsx#L348-L398),
[Details availability](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-content-presence.ts#L17-L35),
[Details glyph](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-pane-header.tsx#L63-L71),
[header toggle](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/styles/chat/startup-layout.css#L523-L555),
[environment host](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-environment.tsx#L45-L48),
[environment changes](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-environment-data.ts#L46-L52),
[diff polling](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-session-workspace-diff.ts#L99-L143),
[desktop task progress](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/pages/chat/components/chat-details-session.tsx#L687-L700)
and [surface motion](https://github.com/openclaw/openclaw/blob/66e3d4d0149138f55ef7b06dd9788968002928c7/ui/src/styles/chat/details.css#L82-L143).
Icon sources are listed in the
[third-party notices](../src/OpenClaw.Tray.WinUI/THIRD_PARTY_NOTICES.md#chat-session-details-card),
and the [fixture proof](GATEWAY_FIXTURE_TESTING.md#session-details-proof)
covers the card end to end.

Pull requests, the cached outputs count, the mobile layout
and moving focus to the composer when the card's details disappear are not yet
ported. Windows enters with a 150-DIP slide and fade on default easing and
slides right while fading on pointer toggle, outside press or Escape; it keeps
its docked shape until the 280 ms exit completes. A docked card also moves the
chat: layout reserves the column as the card opens and releases it as the exit
begins, and each chat slot (the transcript, questions, queue, review, pills and
composer, not the theme artwork) starts at its old position, half the column
(156.5 DIPs) away, and glides to its new one over the same 280 ms, so the chat
slides left as the card arrives and back as it leaves. Keyboard openings,
automatic re-openings and a resize that docks or floats an open card move the
chat at once. Windows animations off makes both transitions immediate. The web slides in and out at its edge on
`cubic-bezier(0.32, 0.72, 0, 1)`; reduced motion uses a 100 ms fade without
translation.
