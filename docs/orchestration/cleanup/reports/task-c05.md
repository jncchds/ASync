# Task C5 report: app code structure

Branch `task/c05-app-structure` (from `cleanup`), pushed. Commits:
- `8ef7de7` refactor(app): one overlay stack in the shell, one cover host and one dialog host
- `3248747` scripts: check-android.sh compiles the Android head without the workload
- `ca0dc31` refactor(app): one selection dialog for Photos, Contacts and Calendars
- `c845c7c` refactor(app): New folder as Kind + Mode + Encryption, a typed refusal
- `bf9ffdd` refactor(app): shared busy flag, error hand-over and folder chooser; FolderViewModel in four parts
- `01fa228` refactor(app): Android-only code in the Android head; theme and start at login as interface defaults
- `562f562` refactor(app): one copy of the phone agent code for Android and iOS
- `fd8b8ba` refactor(app): remove older-agent fallbacks, one-time migrations and unused members
- `ef9261f` refactor(cli): one folder printer for status and folders; agent state in the app's words
- `416f874` docs: the app's structure (overlay stack, shared helpers, platform code, phone agent code); check-android.sh
- `f6d7c4d` fix(agent): control-channel subscribers get the runtime's events (found by the smoke run, see below)
- this report

## What changed
- **One overlay stack** (`ViewModels/Overlay.cs`, `ShellViewModel`): `Push`/`Pop`/`Close`/`Open<T>` over one list instead of
  eight "what is open" properties; `GoBack` pops it. One cover host and one dialog host in `ShellView`; dialog views set
  their own width.
- **One selection dialog:** `SelectionViewModel`/`SelectionView` replace the twin Photos and Collections view models and
  views; `IReadAccess` is the permission they share.
- **New folder form:** one `FolderKind`, one `SyncMode`, one `FolderEncryption` instead of Mode/IsPhotosKind/CollectionKind,
  six radio proxies and two encryption flags; the type radios come from one list. A 403 from the server reaches the app
  as `ControlException.Refused` (`ControlResponse.Refused` on the wire) instead of being recognised by its wording.
- **Shared helpers:** `BusyFlag.Run` (sets and clears a busy flag around work); `ShellViewModel.TryAsync` (the error
  as a value; `RunAsync` shows it) replaces the `TakeError` copies in Enroll, Unlock and Settings;
  `AgentErrors.IsTransient` for the copied exception filters; `ShellViewModel.Post` for the copied
  SynchronizationContext code; `LocalFolderViewModel.ChooseAsync` is the one local-folder chooser (in-app picker with
  phone storage, system picker otherwise). `FolderViewModel` is in four files: status/sync, `.Membership`
  (path, storage, ignore, leaving), `.Conditions`, `.Restore`.
- **Platform code where it belongs:** `PhoneStorage`, `PhoneBrowseScope` and the new `AndroidTexts` live in
  `ASync.App.Android/Shared/` (linked into App.Tests); the shared project sees storage through `IStorageAccess`
  (`Services/StorageAccess.cs`) and has no `content://` checks left. `BackgroundTexts`/`PhotoTexts` have no shared
  default (each head supplies its own). `IPlatformServices.ApplyTheme` and the start-at-login members are default
  interface members; the heads' copies are gone.
- **One copy of the phone agent code:** `ASync.Agent/InAppAgent.cs` (run, throttled app-opened trigger, line logger) is
  used by `AndroidAgent` and `IosAgent`; `NoAgentService` and `PairingLinkInbox` are in `ASync.App/Services`, and
  Android delivers pairing links through the same inbox as iOS.
- **CLI:** `FolderList.Print` is the one folder printer for `status` and `folders`; `AgentStates.Describe`
  (ASync.Agent.Control) gives the agent state in the app's words, also used by the dashboard.
- **Agent fix (not in the brief):** `AgentRuntime.Start` made its `ControlServer` without the runtime's event hub, so the
  server had a hub of its own that nothing published to. Socket subscribers (the desktop app, `async-cli` watchers) got
  only the status sent when they subscribed: enrolling, folders attached in the web UI, sync progress never arrived.
  Present since M4-1, on `main` and `cleanup` (smoke-desktop failed at "enroll by code" on the unchanged `cleanup` copy
  too). One argument; regression test `SingleInstanceTests.ASocketSubscriber_GetsTheRuntimesEvents` (fails without it).
- **Docs:** AGENTS.md "App structure (every head)" plus stale references fixed; CLAUDE.md lists check-android.sh;
  one RELEASE_NOTES bullet under v0.1.10 (2026-12-08).

### Removed
- `PhotosViewModel`, `CollectionsViewModel`, `PhotosView`, `CollectionsView` (→ `SelectionViewModel`/`SelectionView`).
- The eight overlay "is open" properties of `ShellViewModel` and their separate hosts.
- AddFolder: `IsPhotosKind`, `CollectionKind`, the six radio proxy properties, the two encryption flags; the agent's
  "older server" 403-wording branch.
- `TakeError` in Enroll/Unlock/Settings; `FolderViewModel.HasLastResult`, `ChooseFolderText`, `WaitingText`,
  `ChooseSystemFolder` (command); the `DeviceExcludes is not null` older-agent condition in `CanIgnore`.
- Shared-project `PhoneStorage` and its `content://` checks; the heads' `ApplyTheme`/start-at-login copies; the shared
  defaults of `BackgroundTexts`/`PhotoTexts`.
- The Android and iOS copies of the agent run loop, app-opened throttle and logger providers (logcat/console logger
  classes); the iOS-only `PairingLinkInbox` copy.
- `IAgentSession`'s throwing default members and `NoFolders`/`NoPhotos`/`NoCollections`; Settings' "older agent" browsing
  check (`SupportsBrowsing` is now just "enrolled") and its test.
- `LogLineViewModel.Severity`/`IsDebug`; the settable `UpdatesViewModel.CheckInterval`; the `Surface2` and `InputBg` theme
  tokens; an empty csproj ItemGroup, the Assets include and a stale comment.
- iOS one-time migration: `StoreMigration`, `StoreMigrationResult`, `FileProviderDomains.Migration`, the automation's
  migration field, the migration tests and `MakeStore`.
- Android one-time migration: `BackgroundWork.MigrateWorkers`, `BackgroundState.WorkerNames`,
  `BackgroundPlanner.WorkerMigration`/`WorkerNamesVersion`/`MigrateWorkers`, its test, the automation case
  `bg-worker-names` and that part of `scripts/smoke-android-collections.sh`.
- `Format.State` in the CLI (→ `AgentStates.Describe`); "task NN"/"M1"/"for now" references in the files touched.

## Line counts (`.cs`, `.axaml`, `.csproj`)
| Project | Before (`cleanup`) | After | Diff |
|---|---|---|---|
| App | 7156 | 6712 | −444 |
| Desktop | 1223 | 1221 | −2 |
| Android | 5384 | 5482 | +98 (PhoneStorage, browse scope, texts moved in) |
| iOS | 7970 | 7719 | −251 |
| iOS FileProvider | 1524 | 1524 | 0 |
| Cli | 900 | 903 | +3 |
| Agent | 2308 | 2378 | +70 (InAppAgent: was two copies in the heads) |
| Agent.Control | 1307 | 1329 | +22 |
| Client.Core | 9563 | 9540 | −23 |
| App.Tests | 8322 | 8403 | +81 |
| ASync.Tests | 16022 | 16008 | −14 |
| **Total** | **61679** | **61219** | **−460** |

Counted before the agent fix commit (+1 line, +25 test lines).

## Tests
- ASync.Tests: 701 passed, 153 skipped (back-end/PostgreSQL tests without `ASYNC_TEST_*`), 854 total.
- ASync.App.Tests: 381 passed.
- New tests: overlay stack (push/pop/close/open, GoBack); the merged selection dialog is covered by PhotosTests and
  CollectionsTests, now run against `SelectionViewModel`; BusyFlag
  and TryAsync, the shared pairing inbox (a link arriving while the form shows is delivered at once and fills no other
  shell), the socket subscriber getting the runtime's events.
- `dotnet build ASync.slnx`: 0 warnings, 0 errors. `scripts/check-ios.sh` and `scripts/check-android.sh` pass.

## Runtime verification
- `scripts/smoke-desktop.sh` under Xvfb, run on the unchanged `cleanup` tree ("before") and on this branch ("after"):
  - Without the agent fix both stop at "enroll by code" (the app never hears that the agent enrolled).
  - With the one-line agent fix applied to both: **67 checks pass on both, the same 2 fail on both** ("a failing folder
    notifies": after `chmod 000` on the folder, the next sync reports "up to date" instead of "Cannot read", so no
    notification). Not caused by C5; left as an open item.
  - Screenshots (27 each): 17 are pixel-identical (service setup, enroll, enroll small, settings, sign-out, trays, empty
    dashboard). The other 10 differ only in run data: paths (different checkouts), times, snapshot ids, device codes,
    upload progress, and in `unlock-light` a "Every folder runs again." message that had not expired yet. One visible
    behaviour change: while a folder syncs, "Ignored here…" is now disabled like "Change folder…" (same `CanChange`);
    before, `Working` did not refresh that command, so it stayed enabled.
- Android and iOS: **compiled only** (check-android.sh, check-ios.sh; no workload, no device run, no `ios-ci/**` push).
  Android's in-app agent now waits for the folders to load before the app-opened trigger, as iOS already did.
- Stack and processes brought down (`async-desktop-smoke` removed), `dotnet build-server shutdown`, images pruned.

## Decisions
- The `IControlHandler` throwing defaults in ASync.Agent.Control stay: test handlers rely on them, and they are outside
  the app.
- `AgentStatusDto.Browsing` stays nullable (wire DTO; changing it is a contract change, not an app cleanup).
- No global Escape handler: dialogs close with Escape through their IsCancel buttons, as before.
- iOS bookmark folders' ignore tree is unchanged (`UnlistedNote` applies only where phone storage exists).
- `RestorePhotos` errors now go through the folder's `RunAsync` (shown like other folder errors).
- `async-cli status` wording follows the app ("Connected (live updates on)", "Removed from the account: …").

## Open items
- smoke-desktop "a failing folder notifies": an unreadable (`chmod 000`) two-way folder syncs as "up to date" on
  `cleanup` too. Worth a look in the engine/agent (likely from the open-layout work), not in C5's scope.
- The agent fix should reach `main` with this branch (desktop app live updates are broken there).
