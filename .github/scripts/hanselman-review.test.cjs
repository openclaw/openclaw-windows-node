// Run from the repo root: node --test .github/scripts/hanselman-review.test.cjs
"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const review = require("./hanselman-review.cjs");

function fixture({ stale, fallback, malformed, publish = true } = {}) {
  const prompts = [], comments = [], summaries = [];
  const pr = { state: "open", head: { sha: "abc" }, base: { sha: "def" } };
  const summary = {
    addRaw(text) { summaries.push(text); return this; },
    addCodeBlock(text) { summaries.push(text); return this; },
    async write() {},
  };
  const github = { rest: {
    pulls: { get: async opts => ({ data: opts.headers ? "diff --git a/a b/a\n+change" : structuredClone(pr) }) },
    issues: { createComment: async ({ body }) => comments.push(body) },
  } };
  const client = {
    async start() {}, async stop() {},
    async createSession({ model, inference, tools }) {
      assert.deepEqual(tools.availableTools, []);
      return {
        rpc: { model: { getCurrent: async () => ({ modelId: model, ...inference }) } },
        on(name, fn) { if (name === "assistant.usage") fn({ data: { model: fallback && inference.contextTier === "long_context" ? "other" : model } }); },
        async sendAndWait({ prompt }) {
          prompts.push(prompt);
          if (prompts.length === 3) {
            if (stale) pr.head.sha = "new";
            return { data: { content: malformed ? "[]" : JSON.stringify([{ issue: "@team | ![x](url) `<img>", first: "HIGH", second: "not flagged", confidence: 90, disputed: false }]) } };
          }
          await new Promise(resolve => setImmediate(resolve));
          assert.equal(prompts.length, 2);
          return { data: { content: '{"complete":true,"findings":["issue"]}' } };
        },
        async disconnect() {},
      };
    },
  };
  return { prompts, comments, summaries, run: () => review({ github, core: { summary }, repo: { owner: "test", repo: "node" }, number: 3, publish, client }) };
}

for (const publish of [false, true]) test("same skill prompt, single reconciliation, publish=" + publish, async () => {
  const f = fixture({ publish });
  await f.run();
  assert.equal(f.prompts[0], f.prompts[1]);
  assert.match(f.prompts[0], /CRITICAL:.*crash/);
  assert.match(f.prompts[2], /issue/);
  assert.match(f.summaries[0], /base def head abc/);
  assert.doesNotMatch(f.summaries[0], /@team|<img>/);
  assert.match(f.summaries[0], /LOW consensus[\s\S]*90%/);
  assert.deepEqual(f.comments, publish ? f.summaries : []);
});

test("model fallback preserves advisory evidence but prevents consensus", async () => {
  const f = fixture({ fallback: true });
  await assert.rejects(f.run(), /Incomplete/);
  assert.equal(f.prompts.length, 2);
  assert.match(f.summaries.join(""), /issue/);
  assert.equal(f.comments.length, 0);
});

test("a push during reconciliation blocks publication", async () => {
  const f = fixture({ stale: true });
  await assert.rejects(f.run(), /Stale/);
  assert.equal(f.comments.length, 0);
});

test("reconciliation cannot silently drop all findings", async () => {
  const f = fixture({ malformed: true });
  await assert.rejects(f.run(), /Incomplete/);
  assert.match(f.summaries.join(""), /issue/);
  assert.equal(f.comments.length, 0);
});
