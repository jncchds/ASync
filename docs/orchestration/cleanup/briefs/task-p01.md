Task P1 (phones: fix iOS and Android, tested on GitHub) of the ASync cleanup series, before the v0.2.0 release. An orchestrator session runs the series, one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-p01`
- **Branch:** `task/p01-phones`, based on the local `cleanup` branch.
- **Read:**
  - `final-report.md` ("Left for the user to decide": iOS two-way downloads, the Android smoke test, phone screenshots);
  - `reports/task-c07.md`;
  - `.github/workflows/ios.yml` and the phone smoke scripts it runs;
  - AGENTS.md's phone sections.

## Goal
The iOS and Android apps work on the `cleanup` code, proven by smoke tests on GitHub runners: the iOS simulator through `ios.yml`, and an Android emulator through a new workflow. Then v0.2.0 is released from `main`.

## Scope
1. **iOS two-way downloads.**
   - On C7's iOS CI run 48193400006, "Sync now" of a two-way folder said `0 down` although another device had uploaded a file. Edits and deletes from the computer didn't arrive either; uploads from the iPhone worked.
   - The Linux e2e run passes, so look at what the phone does differently:
     - the change-log path;
     - the in-process agent (`InAppAgent`, the shared phone agent code from C5);
     - the open layout from D1/D2;
     - the iOS file store.
   - Compare with ios-ci/25, the last iOS run that passed.
   - Reproduce on Linux if you can (for example a test that drives the phone agent code against a real stack), fix it, and add a regression test.
2. **Android on GitHub.** Add a workflow (for example `.github/workflows/android.yml`) that:
   - builds the APK;
   - runs the Android smoke test on an emulator (for example `reactivecircus/android-emulator-runner` on `ubuntu-24.04` with KVM);
   - is triggered by pushes to `android-ci/**` (like `ios-ci/**`), by version tags, and by `workflow_dispatch`.

   Reuse the existing Android smoke script; C7 updated it for the open layout but never ran it. Fix what it finds.
3. **Phone screenshots:** take them from the CI runs (as artifacts) and refresh `docs/screenshots` for the photos, contacts and calendars folder forms. Send them to the user with SendUserFile.

## CI runs
- iOS runs cost macOS minutes, so keep them few:
  - batch the fixes before each run;
  - push to `ios-ci/p1`, follow the run with `gh run watch`;
  - download the logs and artifacts with `gh run download`.
- Android runs go to `android-ci/p1`.
- Delete both branches on origin when you're done.
- Don't push tags, `main` or `workflow_dispatch` runs; the release is the orchestrator's step.

## Done means
- A green `ios.yml` run and a green Android run on your final commit.
- `dotnet build ASync.slnx` has 0 warnings, and `ASync.Tests` and `ASync.App.Tests` pass.
- `scripts/check-ios.sh` and `scripts/check-android.sh` pass.
- Docs:
  - AGENTS.md and README: the Android workflow, and whatever the fixes change;
  - CLAUDE.md's command list: `android-ci/<task>`;
  - `RELEASE_NOTES.md`: bullets under v0.2.0 (VERSION is 0.2.0; it isn't tagged yet).
- `final-report.md`: the iOS and Android items updated.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
