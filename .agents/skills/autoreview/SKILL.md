---
name: autoreview
description: Structured code review through the shared OpenClaw agent-skills installation.
---

# Auto Review

Use the canonical [autoreview skill](https://github.com/openclaw/agent-skills/tree/main/skills/autoreview).
Read the complete installed `~/.agents/skills/autoreview/SKILL.md` and the references
it requires before reviewing. If installed at another operator-selected location,
use that installation. This repository entrypoint contains no review implementation.

If the skill is missing, report it. Installation requires separate authorization.
Use a current checkout of `https://github.com/openclaw/agent-skills`. Update an
existing checkout or use a fresh clone if `scripts/install-skills.cjs` is missing.
From that checkout, run `node scripts/install-skills.cjs autoreview`. The installer
requires Node.js. On Windows, add `--mode copy` if directory symlinks are unavailable.

Use a Python version supported by the selected `scripts/autoreview` helper.
The current catalog requires Python 3.11 or later. Prefer to run the helper from
the repository being reviewed and preserve that working directory. Follow the
[Windows invocation and result-reading recipe](../../../docs/AGENT_WORKFLOWS.md#run-a-scoped-shared-review)
before launch. Always use `--max-priority P3`, select mode/base explicitly, and
supply required context. Check fresh final report/status, process outcome, and
coverage together; exit zero alone is not a clean P0-P3 assessment.

If Codex CLI is unavailable, follow the canonical skill's independent Copilot
subagent fallback with the same scope, context, and P0-P3 severity. Report its
actual host/model (or unverified identity), coverage, and limitations as a
narrative assessment, not helper status or isolation guarantees. Never use
fallback to bypass failures or findings. Follow all canonical and repository
review requirements.

Keep shared fixes and instructions upstream in `openclaw/agent-skills`. Update
the shared checkout once for all symlinked consumers; reinstall copy-mode skills
after updating their source. Do not add repository-local helpers or test copies.
