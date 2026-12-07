Task C2 (scripts and test tidy) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c02`
- **Branch:** `task/c02-scripts`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md`;
  - `reports/task-c01.md`: C1 removed the direct download routes and switched `smoke-snapshots.cs` to download links;
  - the headers of every file in `scripts/`;
  - `.github/workflows/*.yml`, to see which scripts CI runs.

## Goal
Make `scripts/` small and obvious:
- one end-to-end path for the server;
- shared shell helpers instead of copies;
- no scripts kept only for the history of earlier milestones;
- a `CLAUDE.md` command list that matches what's left.

## Scope
1. **Retire the manual C# smoke checks.** These are `smoke-devices.cs`, `smoke-storage.cs` and `smoke-snapshots.cs` (~450 lines, not in CI).
   - Move every check they make that isn't already covered into `e2e-sync.cs` or into `src/ASync.Tests/Api/*` (the API-level tests on PostgreSQL). Prefer the API tests when the check needs only the server.
   - Then delete the three scripts.
   - Your report lists each check and where it went, or why it was dropped as a duplicate.
2. **Shared shell helpers.** About 10 `smoke-*.sh` scripts repeat `pass`/`fail`/`wait_for`/`api`/`compose`-style helpers. Put them once in `scripts/lib/smoke-common.sh` and source it.
   - Keep each script's behaviour and exit codes.
   - Scripts that run on macOS CI (`smoke-ios*.sh`) must stay bash-3.2 compatible and use BSD-compatible tools. They can't be run here, so `bash -n` them and keep their changes mechanical. C7 runs the iOS CI once.
3. **Other scripts.**
   - Decide on `bench-scan.cs`: it's only cited in old test records. Keep it with a one-line header saying what it measures, or remove it.
   - Check that `e2e-sync.sh`/`e2e-sync.cs`, `smoke-agent-service.sh`, `smoke-packages.sh`, `smoke-update.sh` and `web-shot.mjs` have no dead options or branches for removed features (for example the removed routes).
   - Merge `e2e-sync.sh` into `e2e-sync.cs` if the shell wrapper adds nothing.
4. **Docs.**
   - `CLAUDE.md`'s "Commands"/"Running" lists and README's developer section match the scripts that remain. Smoke lines that no longer exist must go.
   - AGENTS.md mentions of the removed scripts are updated.
5. **Test tidy, only where cheap and obviously right.**
   - Remove tests that exist only for removed code paths, if C1 missed any.
   - Move tests sitting at the root of `src/ASync.Tests` into the matching subfolder (`Api/`, `Engine/`, …) if that makes the layout plainer. Keep the namespaces consistent.
   - Don't rewrite test logic.

Out of scope: product code (except the test project), the web UI, the apps and workflow YAML. Change workflow YAML only if a script it calls is renamed or removed.

## Tests
- `dotnet test src/ASync.Tests` and `src/ASync.App.Tests` pass.
- The new API tests pass with the `async-test` containers up.

## Runtime check
1. `docker compose up -d --build`, then run `e2e-sync` (whatever form it ends in).
2. Run `smoke-agent-service.sh` if the machine allows it. Mind the RAM: about 2.5 GB.
3. Run `bash -n` on every shell script you touched.
4. Bring everything down and prune what you built.

## Docs
- `CLAUDE.md`, README and AGENTS.md as above.
- `RELEASE_NOTES.md`: one bullet, or none if nothing changed for users. Say which in your report.

No UI, no screenshots.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md.
