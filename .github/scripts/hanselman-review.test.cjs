// Run from the repo root. Set REVIEW_DIR to the workflow SDK install for native discovery.
"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const review = require("./hanselman-review.cjs");

if (process.env.REVIEW_DIR) test("Copilot loads the complete trusted skill for the coordinator", async () => {
  await review.withCoordinator(undefined, async (session, definition) => {
    const source = fs.readFileSync(".agents/skills/hanselman-code-review/SKILL.md", "utf8");
    assert.equal(definition.content.trim().replaceAll("\r\n", "\n"), source.trim().replaceAll("\r\n", "\n"));
    const { agent } = await session.rpc.agent.getCurrent();
    assert.equal(agent.name, "coordinator");
    assert.deepEqual(agent.skills, ["hanselman-code-review"]);
  });
});

function fixture({ stale, fallback, malformed } = {}) {
  const comments = [], summaries = [];
  const pr = { state: "open", head: { sha: "abc" }, base: { sha: "def" } };
  const summary = { addRaw(text) { summaries.push(text); return this; }, async write() {} };
  const github = { rest: {
    pulls: { get: async opts => ({ data: opts.headers ? "diff --git a/a b/a\n+change" : structuredClone(pr) }) },
    issues: { createComment: async ({ body }) => comments.push(body) },
  } };
  const handlers = {};
  const coordinate = (_, run) => run({
    on(name, fn) { handlers[name] = fn; },
    async send({ prompt }) {
      assert.match(prompt, /hanselman-code-review/);
      assert.match(prompt, /base def head abc/);
      assert.match(prompt, /diff --git/);
      if (stale) pr.head.sha = "new";
      for (const id of ["a", "b"]) handlers["subagent.started"]({ data: { toolCallId: id } });
      handlers["session.idle"]({});
      for (const model of ["a", "b"]) handlers["subagent.configured"]({ data: { model, reasoningEffort: "high" } });
      for (const id of ["b", "a"]) handlers["subagent.completed"]({ data: {
        toolCallId: id, explicitModelOverride: id, firstDispatchedModel: fallback ? "other" : id,
      } });
      const row = { issue: "@team | ![x](url) `<img>", first: "HIGH", second: "not flagged", confidence: 90, disputed: false };
      handlers["assistant.message"]({ data: { content: JSON.stringify({ complete: true, hasFindings: true, rows: malformed ? [] : [row] }) } });
      handlers["session.idle"]({});
    },
  });
  return { comments, summaries, run: () => review({ github, core: { summary }, repo: { owner: "test", repo: "node" }, number: 3, coordinate }) };
}

test("posts one escaped review in launch order with the rerun command", async () => {
  const f = fixture();
  await f.run();
  assert.match(f.summaries[0], /base def head abc/);
  assert.doesNotMatch(f.summaries[0], /@team|<img>/);
  assert.match(f.summaries[0], /LOW consensus[\s\S]*Issue \| a \| b [\s\S]*90%/);
  assert.deepEqual(f.comments, f.summaries);
  assert.equal(f.comments.length, 1);
  assert.match(f.comments[0], /\/hanselman-review/);
});

for (const [option, error] of [["fallback", /Incomplete/], ["stale", /Stale/], ["malformed", /Missing consensus/]]) {
  test(option + " blocks publication", async () => {
    const f = fixture({ [option]: true });
    await assert.rejects(f.run(), error);
    assert.equal(f.comments.length, 0);
  });
}
