---
name: cleanup-orchestration
description: "ASync cleanup series C1–C7 (minimal app, plain code, UI unification) — how it runs, the user's decisions, progress"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 350c2166-7902-4d4f-8014-c3f81fe62499
  modified: 2026-12-08T20:18:24.141Z
---

Series started 2026-12-07. The orchestrator is session "ASync" (id 350c2166, session id 350c2166-7902-4d4f-8014-c3f81fe62499). It runs from worktree `.claude/worktrees/cleanup` on the integration branch `cleanup`, which is pushed to origin. Task branches `task/cNN-*` merge into `cleanup`; `cleanup` goes into local `main` (never push main). Records live in `docs/orchestration/cleanup/` (plan, briefs/common.md, briefs/task-cNN.md, reports/).

**The user's decisions (2026-12-07):**
- The app should be as minimal as possible, with code that is plain in structure.
- Remove clutter freely; workers decide and report what they removed.
- Compatibility only with the current code state. Drop the older-client, agent and server shims and the old-install migrations. Keep the repository format and the EF migration chain.
- Keep the app automation channels: the smoke tests use them on the shipped packages.

**Why:** the user's request was "code improvements, UI unification, ease of use, removal of deprecated parts".

**How to apply:**
- Follow the orchestrate-tasks skill and [[orchestrated-task-flow]].
- C4 and C6 go mockups first.
- There is one iOS CI run in C7 only.

**Progress:**
- 2026-12-07: plan approved; docs committed on `cleanup`; C1 (server cleanup) brief written.
- 2026-12-07: C1 started — worker "ASync C1 server cleanup" (id b3b57c52), branch task/c01-server.
- 2026-12-07: C1 merged into cleanup (merge after 6e8ff09; CLAUDE.md controller note fixed in 83dd23f); worktree and branches removed, worker stopped. Open for C3: api.ts "Unsupported" BrowseAvailability label is dead.
- 2026-12-07: C2 started — worker "ASync C2 scripts tidy" (id 2f514910), branch task/c02-scripts.
- 2026-12-07: C2 merged into cleanup (47625bb); worktree and branches removed, worker stopped. Note: worker report said session dc9c0e but agent id is 2f514910.
- 2026-12-07: C3 started — worker "ASync C3 web foundations" (id 8e95886b), branch task/c03-web-foundations.
- 2026-12-07 20:15: C3 worker hit the usage limit before any work; resumed (same id 8e95886b). Orchestrator ref is now 406d4e after a restart. A message from noproj-6a relayed backup requirements (no-encryption option; keep the original structure, versions in .async); not part of this series, asked the user.
- 2026-12-07: C3 merged into cleanup (d5a9374). The worker session 8e95886b was still working (the user talked to it after its report), so its worktree and branches are kept; clean up later.
- 2026-12-07: C4 started — worker "ASync C4 web minimal" (id ac2dc7ef), branch task/c04-web-minimal; it begins with mockups for the user.
- 2026-12-07 21:05: C3 worktree and branches removed, worker stopped. C4 had no pid (blocked waiting for mockup feedback) and was revived with --resume. Orchestrator ref is now 4e9735; refs change on every restart, so workers find it by id with `claude agents --json`.
- 2026-12-07: the user added task D1 (open-layout backups design doc, no code; see [[open-layout-backups]]) after C4, before C5.
- 2026-12-08: C4 merged into cleanup (bb728dd); worktree and branches removed, worker stopped. The user said D1 must **implement** (not only design) "in a logical way": the design doc and its questions first, then the implementation in mergeable steps; D2 continues if it doesn't fit in one session.
- 2026-12-08: D1 started — worker "ASync D1 open layout" (id 605169eb), branch task/d01-open-layout.
- 2026-12-08: D1 merged into cleanup (a5cdc14): the design (one copy of history via pending/, default encryption None), the engine, backup runs, the server, and the encryption choice in web and app. The D1 worker was still "working" after its report, so its worktree is kept until it is idle. D2 brief written: media templates, conversion, adoption by hash, E2E Mirror/TwoWay, preserve by file id, stale e2e checks, retiring the old formats.
- 2026-12-08: D2 started — worker "ASync D2 open layout 2" (id b14dad04), branch task/d02-open-layout-2. Still to do: clean up the D1 worktree and worker (605169eb) once it is idle.
- 2026-12-08: D2 merged into cleanup (7898c8f): all 7 steps. D1 and D2 worktrees and branches removed; both workers were already gone. Left for C7: a device-run conversion against a real stack. Still open: a new history-store option for none→encrypted. C5 brief written.
- 2026-12-08: C5 started — worker "ASync C5 app structure" (id 7a987439), branch task/c05-app-structure.
- 2026-12-08: C5 merged into cleanup (merge after 6ae0f11), including the agent fix f6d7c4d (desktop live events, broken since M4-1; must reach main). Worktree and branches removed, worker stopped. The C6 brief adds the smoke-desktop bug: a chmod 000 two-way folder syncs as "up to date".
- 2026-12-08: C6 started — worker "ASync C6 app UI" (id 3b749fec), branch task/c06-app-ui; mockups first.
- 2026-12-08: C6 merged into cleanup (mockups approved by the user; unreadable-root fix 3ecf25c; I fixed an obsolete Bitmap.Save warning a6a20b7). Worktree and branches removed, worker stopped. C7 brief written: full runtime checks, device conversion, one iOS CI run, flaky BackgroundTests, CreatedByDeviceName, none→encrypted history store, docs, final-report.md.
