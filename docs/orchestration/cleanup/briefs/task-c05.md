Task C5 (app code structure) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c05`
- **Branch:** `task/c05-app-structure`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md` (the app findings);
  - `reports/task-d01.md` and `reports/task-d02.md`: the app gained an encryption choice, path templates and end-to-end set-up for Mirror and TwoWay;
  - AGENTS.md's app sections;
  - `src/ASync.App`, `src/ASync.App.Desktop`, `src/ASync.App.Android`, `src/ASync.App.iOS*`, `src/ASync.Cli`, `src/ASync.Agent*`.

## Goal
Make the Avalonia app's code (shared project, heads and CLI) plain and short. That means one navigation mechanism, no twin view models, no Android-only code in the shared project, no fallbacks for older agents, and no one-time migrations of old installs. **The UI looks the same afterwards**; C6 does the visible app pass, mockups first.

## Scope
The survey line numbers date from 2026-12-07 and D1/D2 changed the app since, so check them before relying on them. Commit each step.

1. **Navigation.**
   - `ShellViewModel` has about 8 "what is open" properties: one `Page`, the covers Settings, AddFolder and Log, and the dialogs Unlock, LocalFolder, Ignore, Photos and Collections. Replace them with one overlay stack (`Push`/`Pop`/`Current`) and one host in `ShellView` instead of the 7 copied Border/ContentControl blocks.
   - `GoBack()` pops the stack.
   - Keep the Android back button and Escape working.
2. **Merge twins.** `PhotosViewModel` + `CollectionsViewModel`, and `PhotosView` + `CollectionsView`, become one selection dialog (a base or one class parameterised by kind). Keep the behaviour of both.
3. **Add folder.**
   - Model the form as `FolderKind` + `SyncMode` (+ the encryption choice D1 added), instead of `Mode`/`IsPhotosKind`/`CollectionKind` and six radio proxies.
   - Remove the long `NotifyPropertyChangedFor` lists where computed properties can be raised once.
   - Replace the `e.Message.Contains("Allowed in the web UI under Devices")` check with a typed error. Add one on the server if needed: `ServiceResult` has an error kind since C1.
4. **Shared helpers.**
   - A `RunBusy(Func<Task>)` helper (or similar) for the 13 `Working = true; try … finally Working = false` copies.
   - One error hand-over: `TakeError` is in Enroll and Unlock, and Settings copies `_shell.Message` its own way.
   - One `IsTransient(Exception)` for the 7 copied exception filters.
   - One way to post to the UI thread instead of the 5 `SynchronizationContext` copies.
   - One local-folder chooser shared by `FolderViewModel` and `AddFolderViewModel`.
   - Split `FolderViewModel` (~630 lines) so each part has one job: restore, conditions, membership.
5. **Platform code where it belongs.**
   - Move `PhoneStorage`, the Android default texts (`BackgroundTexts.Android`, `PhotoTexts.Android`) and the `content://` checks into the Android head, behind `IStorageAccess`/the platform interfaces, as iOS keeps its own in its head.
   - Make `ApplyTheme` and the start-at-login trio default interface members, so phones don't stub them.
6. **Shared phone agent code.** Android and iOS duplicate:
   - `NoAgentService`;
   - `EnsureStarted`/`AppOpened` (throttle, run loop, in-process connector);
   - the logger provider;
   - the pairing-link inbox (iOS has a tested `PairingLinkInbox`; Android re-implements it).

   Put one copy of each in shared code (`ASync.App` or `ASync.Agent`), used by both heads.
7. **Remove leftovers** (compatibility only with the current code):
   - the `IAgentSession` default members that throw "update the agent" for older agents;
   - the "older agent" branches (hidden browsing setting, `LogsAsync` message, `CanIgnore` on `DeviceExcludes is not null`);
   - the one-time migrations: the Android worker rename from v0.1.6 (`BackgroundWork`, `BackgroundPlanner.MigrateWorkers`) and the iOS store move into the app group (`IosAppGroup`, `FileProviderDomains`);
   - unused members (`ChooseFolderText`, `HasLastResult`, `WaitingText` if only a test reads it, `LogLineViewModel.IsDebug`/`Severity`, `UpdatesViewModel.CheckInterval`);
   - the `Assets` include with no folder behind it, the unused `Surface2`/`InputBg` tokens and stale csproj comments.
   - **Keep** the automation channels (`Automation*.cs`): the smoke tests use them.
8. **CLI.** One folder-printing and status path instead of the two (`Routed.cs` vs `Program.cs`), with the agent-state wording shared with the app's `Format.State`.

## Tests
- `dotnet test src/ASync.App.Tests` and `src/ASync.Tests` pass.
- Add tests for:
  - the overlay stack (push, pop, back);
  - the merged selection dialog;
  - `RunBusy`;
  - the shared pairing-link inbox, if it moves.
- `scripts/check-ios.sh` passes. Don't push `ios-ci/**`; C7 runs the iOS CI once.
- If an Android build is feasible on this machine (`scripts/package-android.sh`, mind the RAM), build it once. Otherwise say it wasn't built.

## Runtime check
- `XVFB=… scripts/smoke-desktop.sh` passes, with screenshots before and after showing the UI unchanged.
- Bring everything down and prune.

## Docs
- AGENTS.md: the app's structure (navigation, shared phone agent code, where platform code lives).
- `RELEASE_NOTES.md`: one bullet only if users notice anything.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
