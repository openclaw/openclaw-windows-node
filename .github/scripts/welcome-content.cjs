"use strict";

const crypto = require("node:crypto");

const LOCALES = ["en", "fr", "nl", "pt-BR", "zh-CN", "zh-TW"];
const DIRECTORY = "ui/src/i18n/";
const digest = (text) => crypto.createHash("sha256").update(text).digest("hex");
const sourceHash = (text) => digest(text.trim().split(/\s+/).join(" "));

function check(ok, message) {
  if (!ok) throw new Error(message);
}

// Read static catalog literals and en.* aliases, never execute upstream source.
// A new expression shape fails visibly so the monitor cannot silently miss copy.
function catalogObject(source, property, indent, prefix, references = new Map(), split = false) {
  const matches = [...source.matchAll(new RegExp("^" + " ".repeat(indent) + property + ":\\s*(?=\\{)", "gm"))];
  check(matches.length === 1, "Welcome catalog moved or is ambiguous; update its source reader");
  let position = matches[0].index + matches[0][0].length;
  const tokens = /\s+|\/\/[^\r\n]*|\/\*[\s\S]*?\*\/|"(?:\\.|[^"\\])*"|[A-Za-z_$][\w$]*(?:\.[A-Za-z_$][\w$]*)*|[{}:,]/y;
  const values = new Map();
  function next() {
    for (;;) {
      tokens.lastIndex = position;
      const token = tokens.exec(source);
      check(token, "Unsupported welcome expression; update the static catalog reader");
      position = tokens.lastIndex;
      if (!/^\s|^\/\//.test(token[0]) && !token[0].startsWith("/*")) return token[0];
    }
  }
  function object(parent) {
    const names = new Set();
    for (let key = next(); key !== "}"; key = next()) {
      check(/^[A-Za-z_][\w]*$/.test(key) && !names.has(key), "Unsupported or duplicate welcome key");
      names.add(key);
      check(next() === ":", "Invalid welcome catalog property");
      const name = parent + "." + key;
      const value = next();
      if (name === "setup.hint") {
        check(value.startsWith('"') || value === "en.newSession.hint",
          "Unsupported welcome hint; update its source reader");
      }
      if (value === "{") object(name);
      // Setup also forwards unrelated runtime messages, which are not welcome copy.
      else if (prefix !== "setup" || value !== "runtime." + key) {
        const text = value.startsWith('"') ? JSON.parse(value) : references.get(value.replace(/^en\./, ""));
        check(typeof text === "string" && text.trim() && text.length <= 8192,
          "Missing static welcome text; update the source reader");
        values.set(name, text);
      }
      const end = next();
      if (end === "}") return;
      check(end === ",", "Unsupported welcome catalog expression");
    }
  }
  check(next() === "{", "Missing welcome catalog object");
  object(prefix);
  if (split) {
    // Bind the exact object consumed above to both the registration and the exported catalog.
    const before = source.slice(0, matches[0].index).trim().replace(/\s+/g, " ");
    const after = source.slice(position).trim().replace(/\s+/g, " ");
    const declaration = 'import { mergeCatalog } from "../lib/merge-catalog.ts"; '
      + 'import type { TranslationMap } from "../lib/types.ts"; import { en } from "./en.ts"; '
      + "const catalog = { chat: {";
    const registration = ", }, } satisfies TranslationMap; export const registerChatWelcomeEnglish = "
      + "Object.assign(() => mergeCatalog(en, catalog), { catalog, });";
    check(before === declaration && after === registration,
      "Unsupported split welcome catalog binding; update its source reader");
  }
  return values;
}

// Upstream control-ui-i18n-catalog-values.ts accepts either cache objects or
// a language header followed by [segment, source, translation, updated, ...aliases].
function translationMemory(raw, locale) {
  const entries = new Map();
  let sourcePath;
  let previous;
  const invalid = `Unsupported ${locale} translation memory`;
  const nonblank = (value) => typeof value === "string" && value.trim();
  for (const line of raw.split("\n")) {
    if (!line.trim()) continue;
    const row = JSON.parse(line);
    if (Array.isArray(row)) {
      const [segment_id, text, translated, updated, ...segment_ids] = row;
      check(sourcePath && nonblank(segment_id) && !entries.has(segment_id) && typeof text === "string"
        && nonblank(translated) && nonblank(updated) && segment_ids.every(nonblank), invalid);
      entries.set(segment_id, { segment_id, text, translated, segment_ids });
    } else if (row && typeof row.cache_key === "string") {
      check(!sourcePath && nonblank(row.cache_key) && nonblank(row.segment_id)
        && typeof row.text_hash === "string" && /^[a-f0-9]{64}$/.test(row.text_hash)
        && typeof row.translated === "string"
        && (row.segment_ids === undefined || (Array.isArray(row.segment_ids) && row.segment_ids.every(nonblank))), invalid);
      if (row.translated.trim()) entries.set(row.cache_key, row);
    } else {
      // Upstream starts a new group only when the source path changes within a locale.
      check(row && (!previous || Array.isArray(previous)) && nonblank(row.source_path) && row.source_path !== sourcePath
        && row.src_lang === "en" && row.tgt_lang === locale && !("segment_id" in row) && !("cache_key" in row), invalid);
      sourcePath = row.source_path;
    }
    previous = row;
  }
  check(!sourcePath || Array.isArray(previous), invalid);
  return entries;
}

async function readWelcomeContent(github, commit) {
  check(/^[a-f0-9]{40}$/.test(commit), "Welcome source requires an immutable commit");
  const files = ["locales/en.ts", "locales/en-command-palette.ts", "locales/en-new-session-setup.ts",
    ...LOCALES.slice(1).map((locale) => ".i18n/" + locale + ".tm.jsonl")];
  async function read(file) {
    const { data } = await github.request("GET /repos/{owner}/{repo}/contents/{path}", {
      owner: "openclaw", repo: "openclaw", path: DIRECTORY + file, ref: commit,
      headers: { accept: "application/vnd.github.raw+json" }, request: { timeout: 60000 },
    });
    check(typeof data === "string" && Buffer.byteLength(data) <= 16 * 1024 * 1024,
      "Welcome source is missing or exceeds its size budget");
    return data;
  }
  const source = Object.fromEntries(await Promise.all(files.map(async (file) => [file, await read(file)])));
  const base = new Map([
    ...catalogObject(source["locales/en.ts"], "newSession", 2, "newSession"),
    ...catalogObject(source["locales/en.ts"], "welcome", 4, "chat.welcome"),
  ]);
  const setup = catalogObject(source["locales/en-new-session-setup.ts"], "newSession", 2, "setup", base);
  const palette = source["locales/en-command-palette.ts"];
  const declarations = palette.match(/^    welcome:.*$/gm);
  check(declarations?.length === 1, "Welcome catalog moved or is ambiguous; update its source reader");
  const split = declarations[0].trim() === "welcome: registerChatWelcomeEnglish.catalog.chat.welcome,";
  if (split) {
    check(/^import \{ registerChatWelcomeEnglish \} from "\.\/en-chat-welcome\.ts";$/m.test(palette),
      "Unsupported welcome catalog import; update its source reader");
  }
  const welcome = split ? await read("locales/en-chat-welcome.ts") : palette;
  const messages = catalogObject(welcome, "welcome", 4, "chat.welcome", base, split);
  // The split catalog no longer has a generic hint. Report its removal, not the device-only hint.
  check(setup.has("setup.hint") || (split && setup.has("setup.title") && !base.has("newSession.hint")),
    "Welcome hint moved; update its source reader");
  const english = new Map([
    ...[...base].filter(([key]) => key.startsWith("chat.welcome.")),
    ...messages,
  ]);
  if (setup.has("setup.hint")) english.set("newSession.hint", setup.get("setup.hint"));
  check(english.size <= 128 && english.has("chat.welcome.recentSessions")
    && [...english.values()].every((text) => typeof text === "string" && text.trim()),
  "Welcome source is missing or empty; review the copy owner");
  const sourceHashes = new Map([...english].map(([key, text]) => [key, sourceHash(text)]));
  const values = {};
  const legacyValues = {};
  const sorted = [...english].sort(([a], [b]) => a.localeCompare(b));
  for (const locale of LOCALES) {
    const entries = translationMemory(source[".i18n/" + locale + ".tm.jsonl"] ?? "", locale);
    const matches = new Map();
    const legacy = new Map();
    for (const entry of entries.values()) {
      let hash = entry.text_hash;
      for (const key of [entry.segment_id, ...(entry.segment_ids ?? [])]) {
        if (!sourceHashes.has(key)) continue;
        hash ??= sourceHash(entry.text);
        if (hash !== sourceHashes.get(key)) continue;
        // The old reader ignored compact rows and let later aliases replace direct matches.
        if (entry.cache_key) legacy.set(key, entry.translated);
        if (key === entry.segment_id || matches.get(key)?.segment_id !== key) matches.set(key, entry);
      }
    }
    for (const [key, text] of sorted) {
      values[locale + ":" + key] = digest(matches.get(key)?.translated ?? text);
      legacyValues[locale + ":" + key] = digest(legacy.get(key) ?? text);
    }
  }
  return { commit, fingerprint: digest(JSON.stringify(values)), legacyFingerprint: digest(JSON.stringify(legacyValues)), values };
}

module.exports = { readWelcomeContent };
