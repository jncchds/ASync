Task D2 (open layout, part 2) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

Like D1, this is a feature task. It builds on D1's open layout, which the user approved.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-d02`
- **Branch:** `task/d02-open-layout-2`, based on the local `cleanup` branch (D1 is merged into it).
- **Read first:**
  - `docs/design/open-layout.md`, the approved design;
  - `docs/orchestration/cleanup/reports/task-d01.md`, especially "Left for D2";
  - `docs/orchestration/cleanup/notes/open-layout-backups.md`, the user's binding requirements;
  - `docs/orchestration/cleanup/briefs/task-d01.md`.

## Goal
Finish the open layout, so that every folder kind and mode uses it. The user's whole goal should then work end to end: convert an existing backup, switch a folder between encrypted and plain, and adopt an existing Nextcloud tree without re-uploading.

## Scope, in this order
Commit each step. Each step is mergeable.
1. **Photos, contacts and calendars in the open layout** (design section 7):
   - `MediaTree`/`MediaLayout` render paths through the folder's `PathTemplate`, with name-clash suffixes from `Contracts/PathTemplates`;
   - sidecars go in `.async/media`;
   - `MediaRestorer` and `CollectionRestorer` read through `OpenFileAsync`;
   - `FolderService` creates these kinds as `Open`;
   - a template field goes in the web UI's folder form (under Advanced, with the default prefilled) and in the app where a phone creates such a folder.
2. **Conversion jobs** (design section 9):
   - repository → open, replaying the snapshots oldest to newest, with a "latest only" option;
   - encrypted ↔ plain, in place;
   - both are resumable;
   - they run on the server when it holds the key, and on a device or `async-cli` for end-to-end folders;
   - progress is shown live through events, as purges are;
   - a "Convert…" entry goes in the folder's ⋯ menu in the web UI, plus the CLI command.
3. **Adoption by hash** (design section 10):
   - add a gateway `GET storage/hash` (device role, member-only, the same access checks as the other storage endpoints), so a file whose time differs is compared without downloading it;
   - add the Mirror Upload adoption rule.
4. **End-to-end encryption for Mirror and TwoWay:** the server rule, device set-up and unlock. The user's decision was one layout and the same three encryption choices for every mode.
5. **Keep versions after storage copies:** `OpenFolder.PreserveAsync` decides by file id instead of mtime, so a copy that loses modification times still keeps the first replaced version.
6. **The two stale e2e checks** that D1 named.
7. **Retiring the old formats.** Once all of the above works, new folders never use the repository or plain layouts. Make sure the old code paths are only reachable for existing folders and for conversion, and mark them that way in AGENTS.md.

If it doesn't all fit in one session, stop at a clean, tested, pushed step and report exactly what is left. D3 then continues.

## Tests
Engine and API tests for:
- template rendering and clashes on real media trees;
- conversion: a repository with several snapshots becomes open and stays restorable as of every date; encrypted → plain → encrypted round trip; resuming after an interruption;
- adoption by hash;
- E2E Mirror/TwoWay;
- preserve by file id.

All suites must pass, including the `async-test` containers. `scripts/e2e-sync.sh` must have no failing checks.

## Runtime check
- In Docker:
  - convert an old repository Backup folder;
  - turn an encrypted folder plain;
  - adopt an existing WebDAV tree without uploads, and confirm that with the gateway's request log or counters.
- A phone isn't available, so cover the media paths with tests and a stand-in device as C3 did.
- Send the user screenshots of the Convert dialog and the template field.
- Bring the stack down and prune.

## Docs
- The design doc's sections updated as built.
- AGENTS.md and README: conversion, templates and adoption, in a short "Moving from Nextcloud" section.
- `RELEASE_NOTES.md`: one bullet.

When you're done, or stopped at a clean step, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
