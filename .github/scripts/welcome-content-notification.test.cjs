"use strict";

const assert = require("node:assert/strict");
const crypto = require("node:crypto");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const { notifyWelcomeChange } = require("./upstream-gateway-publish.cjs");

const before = "a".repeat(40);
const after = "b".repeat(40);
const trackerBody = "<!-- upstream-gateway-tracker:v1 -->\nHuman notes\n"
  + "<!-- upstream-gateway-owned:begin -->\n"
  + '<!-- upstream-gateway-state:v2:{"current":null,"acknowledged":[],"health":null} -->\n'
  + "<!-- upstream-gateway-owned:end -->";
const context = {
  repo: { owner: "openclaw", repo: "openclaw-windows-node" }, runId: 123,
  eventName: "schedule", ref: "refs/heads/main",
  payload: { repository: { default_branch: "main" } },
};

function sources({ hint = "Choose a workspace.", recent = "Recent chats", french = "Conversations récentes" } = {}) {
  return {
    "locales/en.ts": `export const en = {
  newSession: { hint: ${JSON.stringify(hint)}, title: "New session" },
  chat: {
    welcome: { suggestions: { whatCanYouDo: "What can you do?" } },
  },
};`,
    "locales/en-new-session-setup.ts": `const enNewSessionSetup = {
  newSession: {
    hint: en.newSession.hint,
  },
};`,
    "locales/en-command-palette.ts": `const enCommandPalette = {
  chat: {
    welcome: {
      recentSessions: ${JSON.stringify(recent)},
      suggestions: {
        whatCanYouDo: en.chat.welcome.suggestions.whatCanYouDo,
        summarizeRecentSessions: "Summarize my recent sessions",
        configureChannel: "Help me configure a channel",
        checkSystemHealth: "Check system health",
      },
    },
  },
};`,
    ".i18n/fr.tm.jsonl": JSON.stringify({ cache_key: "recent", segment_id: "chat.welcome.recentSessions",
      text_hash: crypto.createHash("sha256").update("Recent chats").digest("hex"), translated: french }) + "\n",
    ".i18n/nl.tm.jsonl": "", ".i18n/pt-BR.tm.jsonl": "", ".i18n/zh-CN.tm.jsonl": "", ".i18n/zh-TW.tm.jsonl": "",
  };
}

function receiver() {
  const state = { head: before, sources: { [before]: sources(), [after]: sources() }, comments: [], writes: [], calls: [],
    tracker: { number: 1829, state: "open", body: trackerBody },
    trackerReads: 0, closeAtEffect: false, uncertainPost: false };
  const github = { async request(route, args) {
    state.calls.push({ route, args });
    assert.equal(args.owner, "openclaw");
    if (route === "GET /repos/{owner}/{repo}/commits/main") {
      assert.equal(args.repo, "openclaw");
      return { data: { sha: state.head } };
    }
    if (route === "GET /repos/{owner}/{repo}/contents/{path}") {
      assert.equal(args.repo, "openclaw");
      assert.equal(args.headers.accept, "application/vnd.github.raw+json");
      const file = args.path.replace(/^ui\/src\/i18n\//, "");
      assert.ok(Object.hasOwn(state.sources[args.ref], file), "Missing pinned source " + file);
      return { data: state.sources[args.ref][file] };
    }
    assert.equal(args.repo, "openclaw-windows-node");
    assert.equal(args.issue_number, 1829);
    if (route === "GET /repos/{owner}/{repo}/issues/{issue_number}") {
      if (++state.trackerReads > 1 && state.closeAtEffect) state.tracker.state = "closed";
      return { data: state.tracker };
    }
    if (route === "GET /repos/{owner}/{repo}/issues/{issue_number}/comments") return { data: state.comments };
    if (route === "POST /repos/{owner}/{repo}/issues/{issue_number}/comments") {
      state.writes.push(args);
      state.comments.push({ id: state.comments.length + 1, body: args.body, user: { id: 41898282 } });
      if (state.uncertainPost) throw new Error("Connection lost after GitHub accepted the comment");
      return { data: { id: state.comments.length } };
    }
    assert.fail("Unexpected API effect: " + route);
  } };
  return { state, send: (options = {}) => notifyWelcomeChange({ github, context, reportOnly: false, ...options }) };
}

function splitSources() {
  const files = sources({ recent: "Recent sessions" });
  files["locales/en.ts"] = files["locales/en.ts"].replace('hint: "Choose a workspace.", ', "");
  files["locales/en-new-session-setup.ts"] = `const enNewSessionSetup = {
  newSession: {
    requiredWorkerHint: "Choose a device.",
    requiredWorkerChanged: runtime.requiredWorkerChanged,
    title: en.newSession.title,
  },
};`;
  const catalog = files["locales/en-command-palette.ts"].replace("enCommandPalette", "catalog");
  files["locales/en-chat-welcome.ts"] = `import { mergeCatalog } from "../lib/merge-catalog.ts";
import type { TranslationMap } from "../lib/types.ts";
import { en } from "./en.ts";

${catalog.replace("};", "} satisfies TranslationMap;")}

export const registerChatWelcomeEnglish = Object.assign(() => mergeCatalog(en, catalog), {
  catalog,
});`;
  files["locales/en-command-palette.ts"] = `import { registerChatWelcomeEnglish } from "./en-chat-welcome.ts";
const enCommandPalette = {
  chat: {
    welcome: registerChatWelcomeEnglish.catalog.chat.welcome,
  },
};`;
  return files;
}

test("split welcome catalog reports removed hints and changed copy against the inline baseline", async () => {
  const h = receiver();
  await h.send();
  h.state.head = after;
  h.state.sources[after] = splitSources();
  const result = await h.send({ reportOnly: true });
  assert.equal(result.action, "would-notify");
  assert.deepEqual(result.changedKeys, ["en", "fr", "nl", "pt-BR", "zh-CN", "zh-TW"].flatMap(
    (locale) => [locale + ":chat.welcome.recentSessions", locale + ":newSession.hint"]));
  assert.equal(h.state.writes.length, 1);
});

test("a disconnected split welcome registration cannot reuse a stale fingerprint or record a baseline", async () => {
  for (const [from, to] of [
    ["  catalog,", '  catalog: { chat: { welcome: { recentSessions: "Different" } } },'],
    ["mergeCatalog(en, catalog)", "mergeCatalog(en, {})"],
    ["const catalog =", 'const catalog = { chat: { welcome: {} } };\nconst unused ='],
  ]) {
    const h = receiver();
    h.state.sources[before] = splitSources();
    await h.send();
    h.state.head = after;
    const files = splitSources();
    files["locales/en-chat-welcome.ts"] = files["locales/en-chat-welcome.ts"].replace(from, to);
    h.state.sources[after] = files;
    await assert.rejects(h.send(), /welcome catalog/i);
    assert.equal(h.state.writes.length, 1);
    h.state.comments = [];
    await assert.rejects(h.send(), /welcome catalog/i);
    assert.equal(h.state.writes.length, 1);
  }
});

test("unknown welcome aliases or unsupported hints are not treated as removed copy", async () => {
  for (const [file, from, to, error] of [
    ["en-command-palette", "registerChatWelcomeEnglish.catalog", "other.catalog", /Welcome catalog moved/],
    ["en-command-palette", "./en-chat-welcome.ts", "./other.ts", /Unsupported welcome catalog import/],
    ["en-command-palette", "    welcome:", "    welcome: {},\n    welcome:", /ambiguous/],
    ["en-new-session-setup", "title: en.newSession.title,", "hint: runtime.hint,", /Unsupported welcome hint/],
    ["en-new-session-setup", "newSession: {", "other: {", /Welcome catalog moved/],
    ["en", 'title: "New session"', 'title: "New session", hint: "Still here"', /Welcome hint moved/],
  ]) {
    const h = receiver();
    const files = splitSources();
    const key = `locales/${file}.ts`;
    files[key] = files[key].replace(from, to);
    h.state.sources[before] = files;
    await assert.rejects(h.send(), error);
    assert.equal(h.state.writes.length, 0);
  }
});

test("nightly monitoring records one baseline, stays quiet for unchanged content, and preserves tracker notes", async () => {
  const h = receiver();
  assert.equal((await h.send()).action, "baseline-recorded");
  assert.match(h.state.writes[0].body, /not a claim that Windows wording already matches/);
  h.state.head = after;
  h.state.sources[after]["locales/en.ts"] += "\n// Unrelated source edit\n";
  h.state.sources[after][".i18n/fr.tm.jsonl"] += JSON.stringify({ cache_key: "other",
    segment_id: "unrelated", text_hash: crypto.createHash("sha256").update("Other").digest("hex"),
    translated: "Autre texte" }) + "\n";
  assert.equal((await h.send()).action, "unchanged");
  assert.equal(h.state.writes.length, 1);
  assert.equal(h.state.tracker.body, trackerBody);
});

test("translation-only changes post one actionable native-copy notice; copied human markers cannot suppress it", async () => {
  const h = receiver();
  await h.send();
  h.state.comments.push({ ...h.state.comments[0], user: { id: 7 } });
  h.state.head = after;
  h.state.sources[after] = sources({ french: "Chats récents" });
  const result = await h.send();
  assert.equal(result.action, "notified");
  assert.deepEqual(result.changedKeys, ["fr:chat.welcome.recentSessions"]);
  const body = h.state.writes[1].body;
  assert.ok(body.includes("https://github.com/openclaw/openclaw/compare/" + before + "..." + after));
  assert.match(body, /Strings\/\*\/Resources\.resw/);
  assert.match(body, /all seven languages/);
  assert.match(body, /does not start an agent or change the app/);
  assert.equal((await h.send()).action, "unchanged");
  assert.equal(h.state.writes.length, 2);
});

test("English changes update all six effective locales and stale translations fall back", async () => {
  const h = receiver();
  await h.send();
  h.state.head = after;
  h.state.sources[after] = sources({ recent: "Your recent chats" });
  assert.deepEqual((await h.send()).changedKeys, [
    "en:chat.welcome.recentSessions", "fr:chat.welcome.recentSessions", "nl:chat.welcome.recentSessions",
    "pt-BR:chat.welcome.recentSessions", "zh-CN:chat.welcome.recentSessions", "zh-TW:chat.welcome.recentSessions",
  ]);
});

test("hint literals, added and removed welcome keys, and translation segment aliases are observed", async () => {
  const h = receiver();
  const entry = JSON.parse(h.state.sources[before][".i18n/fr.tm.jsonl"]);
  entry.segment_ids = [entry.segment_id];
  entry.segment_id = "unrelated";
  h.state.sources[before][".i18n/fr.tm.jsonl"] = JSON.stringify(entry) + "\n";
  await h.send();
  h.state.head = after;
  h.state.sources[after]["locales/en-new-session-setup.ts"] = h.state.sources[after]["locales/en-new-session-setup.ts"]
    .replace("en.newSession.hint", '"Start here."');
  h.state.sources[after]["locales/en-command-palette.ts"] = h.state.sources[after]["locales/en-command-palette.ts"]
    .replace('        checkSystemHealth: "Check system health",', '        planToday: "Plan today",');
  const result = await h.send();
  assert.equal(result.changedKeys.length, 18);
  assert.ok(result.changedKeys.includes("en:chat.welcome.suggestions.checkSystemHealth"));
  assert.ok(result.changedKeys.includes("fr:chat.welcome.suggestions.planToday"));
  assert.ok(result.changedKeys.includes("zh-TW:newSession.hint"));
  assert.ok(!result.changedKeys.includes("fr:chat.welcome.recentSessions"));
});

const header = { source_path: "ui/src/i18n/locales/fr.ts", src_lang: "en", tgt_lang: "fr" };
const otherHeader = { ...header, source_path: "ui/src/i18n/locales/fr-other.ts" };
const recentKey = "chat.welcome.recentSessions";
const recentRow = [recentKey, "Recent chats", "Conversations récentes", "2026-09-04T08:05:26.979Z"];
const jsonl = (...rows) => rows.map((row) => JSON.stringify(row)).join("\n");

test("compact rows match object translations, prefer fresh primary IDs and normalize alias sources", async () => {
  const h = receiver();
  const file = ".i18n/fr.tm.jsonl";
  const entry = JSON.parse(h.state.sources[before][file]);
  h.state.sources[before][file] = jsonl({ ...entry, translated: "Replaced" }, entry);
  await h.send();
  h.state.head = after;
  const alias = ["other", " Recent  chats ", recentRow[2], recentRow[3], "unused", recentKey];
  const competing = ["first", "Recent chats", "Different", recentRow[3], recentKey];
  for (const rows of [
    [recentRow, competing], [competing, recentRow], [competing, alias],
    [competing, otherHeader, alias, header, recentRow],
    [[recentKey, "Old", "Stale", recentRow[3]], alias],
  ]) {
    h.state.sources[after][file] = jsonl(header, ...rows);
    assert.equal((await h.send({ reportOnly: true })).action, "unchanged");
  }
  h.state.sources[after][file] = jsonl(header, [recentKey, "Old", "Stale", recentRow[3]]);
  assert.deepEqual((await h.send()).changedKeys, ["fr:" + recentKey]);
  h.state.sources[after][file] = "";
  assert.equal((await h.send()).action, "unchanged");
});

// Captured with the object-only reader on the compact French fixture.
const fallbackFingerprint = "e17106155215c1078f723f081ea11dc026786a5cfbb5dfb612a355cdcd8effc6";
function legacyMarker(fingerprint = fallbackFingerprint) {
  return { user: { id: 41898282 }, body: `<!-- upstream-welcome-copy:v1:${before}:${fingerprint} -->\n` };
}

test("a verified English-fallback marker compares corrected copy without a migration notice", async () => {
  const h = receiver();
  const file = ".i18n/fr.tm.jsonl";
  h.state.comments.push(legacyMarker());
  h.state.sources[before][file] = h.state.sources[after][file] = jsonl(header, recentRow);
  const result = await h.send();
  assert.equal(result.action, "unchanged");
  assert.notEqual(result.fingerprint, fallbackFingerprint);
  h.state.head = after;
  assert.equal((await h.send()).action, "unchanged");
  assert.equal(h.state.writes.length, 0);
  h.state.sources[after][file] = jsonl(header, [recentKey, "Recent chats", "Chats récents", recentRow[3]]);
  const notice = await h.send();
  assert.equal(notice.action, "notified");
  assert.deepEqual(notice.changedKeys, ["fr:" + recentKey]);
  assert.equal(h.state.writes.length, 1);
  assert.deepEqual(h.state.writes[0].body.match(/^- .*$/gm), ["- `fr:chat.welcome.recentSessions`"]);
  assert.equal((await h.send()).action, "unchanged");
  assert.equal(h.state.writes.length, 1);
});

test("unavailable or malformed prior memory cannot advance a legacy marker", async () => {
  const h = receiver();
  h.state.comments.push(legacyMarker());
  h.state.head = after;
  const file = ".i18n/fr.tm.jsonl";
  h.state.sources[after][file] = "";
  h.state.sources[before][file] = undefined;
  await assert.rejects(h.send(), /Welcome source is missing/);
  h.state.sources[before][file] = jsonl(header, recentRow, header);
  await assert.rejects(h.send(), /translation memory/i);
  assert.equal(h.state.writes.length, 0);
});

test("only a verified marker can report a real change back to English", async () => {
  const h = receiver();
  const file = ".i18n/fr.tm.jsonl";
  h.state.comments.push(legacyMarker());
  h.state.head = after;
  h.state.sources[after][file] = "";
  await assert.rejects(h.send(), /baseline no longer matches/);
  h.state.sources[before][file] = jsonl(header, recentRow);
  h.state.comments[0] = legacyMarker("0".repeat(64));
  await assert.rejects(h.send(), /baseline no longer matches/);
  assert.equal(h.state.writes.length, 0);
  h.state.comments[0] = legacyMarker();
  assert.deepEqual((await h.send()).changedKeys, ["fr:" + recentKey]);
});

test("unsupported translation memories fail before recording a baseline", async () => {
  const entry = JSON.parse(sources()[".i18n/fr.tm.jsonl"]);
  for (const rows of [
    [recentRow], [{}], [null], [{ ...header, tgt_lang: "nl" }, recentRow],
    [header], [header, header, recentRow], [header, otherHeader, recentRow],
    [header, recentRow, otherHeader], [header, recentRow, header, ["other", ...recentRow.slice(1)]],
    [{ ...header, source_path: " " }, recentRow], [header, [...recentRow, " "]],
    [header, recentRow.slice(0, 3)], [header, [...recentRow, 1]], [header, recentRow, recentRow],
    [header, [recentKey, "Recent chats", " ", recentRow[3]]], [header, entry], [entry, header],
    [{ ...entry, segment_ids: "not an array" }], [{ ...entry, text_hash: undefined }],
    [{ ...entry, text_hash: "truncated" }], [{ ...entry, translated: "" }, header, recentRow],
  ]) {
    const h = receiver();
    h.state.sources[before][".i18n/fr.tm.jsonl"] = jsonl(...rows);
    await assert.rejects(h.send(), /translation memory/i);
    assert.equal(h.state.writes.length, 0);
  }
});

test("report-only and disabled-write observations never establish or advance a notification baseline", async () => {
  const h = receiver();
  assert.equal((await h.send({ reportOnly: true })).action, "baseline-needed");
  assert.equal(h.state.writes.length, 0);
  await h.send();
  h.state.head = after;
  h.state.sources[after] = sources({ french: "Chats récents" });
  for (const options of [
    { reportOnly: true }, { reportOnly: undefined },
    { context: { ...context, eventName: "workflow_dispatch", payload: { ...context.payload, inputs: { report_only: true } } } },
  ]) assert.equal((await h.send(options)).action, "would-notify");
  assert.equal(h.state.writes.length, 1);
  assert.equal((await h.send()).action, "notified");
});

test("foreign, non-default and unexpected event contexts cannot invoke the monitor", async () => {
  for (const changed of [
    { ...context, repo: { owner: "elsewhere", repo: "openclaw-windows-node" } },
    { ...context, ref: "refs/heads/feature" }, { ...context, eventName: "pull_request" },
    { ...context, eventName: "repository_dispatch", payload: { ...context.payload, action: "unexpected" } },
  ]) {
    const h = receiver();
    await assert.rejects(h.send({ context: changed }), /Invalid welcome observation/);
    assert.equal(h.state.calls.length, 0);
  }
});

test("damaged source, baseline and tracker state fail visibly before any comment", async () => {
  for (const alter of [
    (state) => { state.tracker.state = "closed"; },
    (state) => { state.tracker.body = "No marker"; },
    (state) => { state.closeAtEffect = true; },
    (state) => { state.sources[before]["locales/en.ts"] = "No welcome catalog"; },
    (state) => { state.sources[before]["locales/en-new-session-setup.ts"] = "No hint"; },
    (state) => { state.sources[before][".i18n/fr.tm.jsonl"] = "Not JSON"; },
    (state) => { state.comments.push({ user: { id: 41898282 }, body: "<!-- upstream-welcome-copy:v1:damaged -->" }); },
    (state) => { state.sources[before]["locales/en-command-palette.ts"] = state.sources[before]["locales/en-command-palette.ts"]
      .replace('"Recent chats"', '(() => { throw new Error("must not execute"); })()'); },
  ]) {
    const h = receiver();
    alter(h.state);
    await assert.rejects(h.send());
    assert.equal(h.state.writes.length, 0);
  }
});

test("an uncertain accepted POST is reconciled on the next observation without a duplicate", async () => {
  const h = receiver();
  h.state.uncertainPost = true;
  await assert.rejects(h.send(), /Connection lost/);
  assert.equal(h.state.writes.length, 1);
  assert.equal((await h.send()).action, "unchanged");
  assert.equal(h.state.writes.length, 1);
});

test("welcome collection runs with the existing nightly triggers, read-only switch and health reporting", () => {
  const workflow = fs.readFileSync(path.join(__dirname, "../workflows/upstream-gateway-protocol.yml"), "utf8");
  const welcome = workflow.split("\n  welcome-copy:")[1];
  assert.match(workflow, /cron: "41 5 \* \* \*"/);
  assert.match(workflow, /needs: \[observe, publish, implement, welcome-copy\]/);
  assert.match(workflow, /needs\.welcome-copy\.result == 'failure'/);
  assert.match(welcome, /vars\.UPSTREAM_GATEWAY_MONITOR_ENABLED != 'true'/);
  assert.match(welcome, /github\.event_name == 'workflow_dispatch' && inputs\.report_only/);
  assert.match(welcome, /reportOnly: process\.env\.REPORT_ONLY !== "false"/);
  assert.match(welcome, /retries: 0/);
  assert.doesNotMatch(welcome, /COPILOT_GITHUB_TOKEN|needs:|client_payload/);
  const ci = fs.readFileSync(path.join(__dirname, "../workflows/ci.yml"), "utf8");
  assert.match(ci, /node --test \.github\/scripts\/welcome-content-notification\.test\.cjs/);
});
