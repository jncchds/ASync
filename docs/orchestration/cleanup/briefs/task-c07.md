Task C7 (end-to-end check and docs) of the ASync cleanup series, the last task. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c07`
- **Branch:** `task/c07-final`, based on the local `cleanup` branch.
- **Read:** `plan.md`, and every report in `reports/` (C1–C6, D1, D2). Their "Open items" sections are your input.

## Goal
Prove that the whole `cleanup` branch works end to end, close the small open items, and leave the docs describing what the code is now. After C7 the orchestrator merges `cleanup` into local `main`.

## Runtime checks
Run one heavy job at a time; the machine has little RAM. Bring each stack down and prune before the next.

1. **Server and web UI:** the full stack with `docker compose up -d --build`. Click through the web UI's main pages (Folders, Devices, Storage, Alerts, Account) in light and dark at 1280 and 390 px, and send the screenshots to the user.
2. **`scripts/e2e-sync.sh`** (with `NO_DOCKER_AGENT=1` if RAM is short) passes.
3. **The remaining smoke scripts:** `smoke-agent-service.sh`, `smoke-packages.sh` and `XVFB=… smoke-desktop.sh` pass. Run `smoke-update.sh` too if packaging works on this machine.
4. **A conversion run from a device against a real stack**, which D2 left untried. Against the Docker stack:
   - an end-to-end folder in the old repository layout, converted to the open layout with `async-cli convert`;
   - an encrypted open folder converted to plain;
   - after each conversion, a snapshot restores and the agent keeps syncing.
5. **The Android emulator smoke test**, if this machine allows it. Otherwise say it wasn't run.
6. **One iOS CI run:**
   - `git push origin HEAD:ios-ci/c7`, then watch the run with `gh run watch`;
   - fix what fails and push to the same branch, keeping the run count low;
   - delete the `ios-ci/c7` branch on origin afterwards.

Fix anything these checks find, each fix as its own commit with a test where one fits.

## Open items to close
- **`BackgroundTests.AFolder_ShowsItsConditions_AndWhatItWaitsFor`** failed once in C6. Find the race and make the test deterministic.
- **`Folder.CreatedByDeviceName`** is written but never read. Remove it (with a `dotnet ef migrations add` migration), or show it where the web UI would use it. Choose the simpler of the two and say which.
- **No encryption → encrypted:** D2's conversion can't yet give the folder a new history store. Look at what's missing. If it's small, add it; otherwise describe it in the final report as a follow-up for the user.
- Any other item from the reports that is small and clearly in scope. List the rest in the final report.

## Docs
- **AGENTS.md:** read it in full. Remove what no longer exists, and make sure each section matches the code: server structure (C1), scripts (C2), web UI components (C3/C4), the open layout (D1/D2), the app's structure and theme (C5/C6).
- **README.md:** the same for the user docs: settings table, screenshots, commands.
- **CLAUDE.md:** commands and the architecture table still correct.
- **`RELEASE_NOTES.md`:** v0.1.10's heading carries today's date. Tidy its bullets into a short summary a user can read: what's new, what changed, what was removed, the fixes.

## Final report
Besides your task report (`reports/task-c07.md`), write `docs/orchestration/cleanup/final-report.md`:
- what the series changed, task by task, in a few lines each;
- line counts before and after (server, engine, web UI, app), from the reports and a fresh count;
- what was removed for users (pages, options, routes);
- every check run in C7 and its result;
- the open items left for the user to decide.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
