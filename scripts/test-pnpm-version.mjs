// Regression for the dependency-free native source-build manager gate.
// Run with: node scripts/test-pnpm-version.mjs
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const checker = fileURLToPath(new URL("./check-pnpm-version.mjs", import.meta.url));
function check(args, expected) {
  const result = spawnSync(process.execPath, [checker, ...args], { encoding: "utf8" });
  assert.equal(result.error, undefined);
  assert.equal(result.status, expected, result.stderr || result.stdout);
  return result;
}

for (const [version, status] of [
  ["11.28.4", 0],
  ["12.0.0-rc.1", 0],
  ["12.0.0", 1],
  ["12.5.1", 1],
  ["12.9.999", 1],
  ["12.10.0-rc.1", 1],
  ["12.10.0", 0],
  ["12.15.0+sha512.abc", 0],
  ["13.0.0-rc.1", 0],
  ["@pnpm/exe.win32-x64@12.5.1", 1],
  ["npm@12.15.0", 2],
  ["latest", 2],
  ["12.x", 2],
  ["12.01.0", 2],
  ["12.10.0.1", 2],
  ["9007199254740992.0.0", 2],
]) {
  test(`selected manager ${version}`, () => check([version], status));
}

test("declared manager and devEngines selectors are checked before install", () => {
  const directory = mkdtempSync(join(tmpdir(), "openclaw-pnpm-check-"));
  const manifest = join(directory, "package.json");
  try {
    for (const [value, status] of [
      [{ packageManager: "pnpm@12.5.1+sha512.abc" }, 1],
      [{ packageManager: "pnpm@12.15.0" }, 0],
      [{ packageManager: "pnpm@latest" }, 2],
      [{ packageManager: "npm@12.15.0" }, 2],
      [{ packageManager: "pnpm@12.15.0", devEngines: { packageManager: { name: "pnpm", version: "12.5.1" } } }, 1],
      [{ packageManager: "pnpm@12.15.0", devEngines: { packageManager: [{ name: "npm", version: "11.19.1" }, { name: "@pnpm/exe", version: "12.10.0-rc.1" }] } }, 1],
    ]) {
      writeFileSync(manifest, JSON.stringify(value));
      const result = check(["--package-json", manifest], status);
      if (status === 0) assert.equal(result.stdout, value.packageManager);
    }
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});
