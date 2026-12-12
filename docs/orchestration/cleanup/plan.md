# ASync cleanup series: simpler code, one UI language, less clutter

## Context
The project grew through 26 feature tasks, one worker session each. The result works, but it carries leftovers:
- duplicated code paths;
- compatibility branches for older clients;
- five different confirm/prompt mechanisms in the web UI;
- a desktop/phone app styled differently from the web UI;
- screens with more buttons and settings than a minimal app needs.

**Goal:** the same product with fewer screens, fewer options, one consistent look, and code laid out plainly.

**Your decisions:**
- **Run mode:** orchestrated tasks (orchestrate-tasks skill). Merge into **local `main`**, per project memory; never push `main`.
- **Compatibility:** only with the current code state. Shims for older apps, agents and servers go. So do one-time migrations of older installs (Android worker rename from v0.1.6, iOS store move). Things that stay:
  - the repository format on storage (permanent by AGENTS.md);
  - the EF migration chain (existing databases need it). No squash.
- **Clutter:** workers remove it by their own judgement and report what they removed. The UI tasks still use the standing "mockups first" rule, so you see each changed screen before it is built.

**What stays as is, and why:**
- **App automation channels (~2,700 lines):** the smoke tests drive the shipped packages through them (`smoke-update.sh` uses the AppImage, the iOS CI runs Release).
- **Single-implementation interfaces in Core:** each has a test fake.

## Survey findings that drive the tasks (summary)
- **Server (`src/ASync.Api`):**
  - `DeviceMediaService` and `DeviceCollectionsService` are near copies, and so are `MediaController` and `CollectionsController`.
  - Snapshot and plain-file download plumbing is duplicated: `WithFolderAsync`, `SafeFileName`/`Ascii`, the download tickets.
  - `ServiceResult` is turned into HTTP results by hand in about 25 places, with status codes chosen by comparing error strings.
  - The three schedulers are the same loop.
  - `FolderService.cs` (678 lines) does six jobs.
  - `Program.cs` is 273 flat lines.
- **Routes nothing uses:**
  - direct snapshot `file`/`zip`/`merged`, used only by `scripts/smoke-snapshots.cs`;
  - plain `files/download`;
  - `GET /api/purges/{id}`.
- **"Older ASync" branches:** `DeviceBrowseService.cs:87`, `DeviceMediaService.cs:47`, `DeviceCollectionsService.cs:60`, `SyncHub.cs:65`, `Contracts/Browse.cs:46`, `Presets.cs:138`.
- **Dead members:** `Repository.BlobCount`, `ToDto(Device)` and the throwing default interface method.
- **Comments:** about 45 "task NN" and M1/M2 notes.
- **Web UI (`src/async-ui`):**
  - Confirms and edits use `confirm()`/`prompt()` (10 call sites), click-twice, type-the-name and inline panels. There is no dialog component.
  - Status pills are rebuilt in 7 places. Bug: `Folders.tsx:313` uses `kind==='Overdue'` instead of `isWarningKind`.
  - The load/sync-event/error pattern is written 5 times, and the try/catch action wrapper about 15 times.
  - Twin components: StorageBackendForm ≈ AlertChannelForm, MediaSelectionFields ≈ CollectionSelectionFields, Snapshot ≈ PlainFileBrowser parts, and the two Delete panels.
  - `index.css` writes the dark tokens twice and repeats panel and list classes.
  - Old-server `?.`/`??` branches in `api.ts` and the pages.
  - Some sections are duplicated (usage, problems, credits ×3, device approval split in two), and folder and device forms are long.
- **App (`src/ASync.App` + heads):**
  - Bug: `{DynamicResource Border}` in `PhotosView.axaml:50` and `CollectionsView.axaml:33`.
  - The dialog shadow is copied 6 times, and `TextWrapping` is set 103 times without need.
  - `ShellViewModel` has 8 overlay properties and a hand-written `GoBack`.
  - `PhotosViewModel` and `CollectionsViewModel` are twins.
  - AddFolder mixes kind and mode.
  - 13 copies of the `Working` try/finally pattern.
  - Android-only code sits in the shared project.
  - The Android and iOS in-process agent hosts, `NoAgentService` and the pairing-link inbox are duplicated.
  - `IAgentSession` has throwing defaults for older agents.
  - `Format.Alert` lacks labels for the quota and storage alerts.
  - The folder card can show 12 buttons.
  - The CLI has two folder-printing paths.

## Task series
Records go in `docs/orchestration/cleanup/`: `README.md`, `plan.md` (this plan), `briefs/common.md`, `briefs/task-NN.md`, `reports/task-NN.md`, `mockups/<view>/`, `notes/`.

**Every worker:**
- works in `.claude/worktrees/task-cNN` on branch `task/cNN-<name>`, from local `main`;
- removes what it judges to be clutter and lists the removals in its report;
- updates `AGENTS.md`, `README.md` and `RELEASE_NOTES.md` (the version check-bump rule; currently 0.1.10, not yet released).

| # | Task | Scope |
|---|---|---|
| C1 | Server cleanup | Delete the unused routes, the older-client branches, the dead members and the stale comments. Merge the media and collections services and controllers into one. Share the download plumbing (one helper for the filter, file names and tickets). Give `ServiceResult` an error kind and one `ToActionResult()`, plus an owner-lookup helper. One scheduler base class. Split `FolderService` (mapping / repository setup / membership / maintenance). Move `Program.cs` registrations into `Add*` extensions. Put the options classes in their own files, document every config section in `appsettings.Local.example.json`, and fix the hosted-service folder naming. Tests updated, `dotnet test` green on PostgreSQL too. |
| C2 | Scripts and test tidy | Add `scripts/lib/smoke-common.sh` for the shared shell helpers. Fold `smoke-devices.cs`, `smoke-storage.cs` and `smoke-snapshots.cs` into `e2e-sync.cs` or the Api tests, then delete them. Update `CLAUDE.md`'s command list. |
| C3 | Web UI foundations (no visual redesign) | Add `Dialog`/`ConfirmDialog`/`PromptDialog`, `StatusPill`, `Loading`/`Empty`/`ErrorMessage`, `useResource(fetcher, events)` and `useAction`. Replace `confirm`/`prompt` and the hand-written patterns. Merge the twin components. Move the UI helpers out of `api.ts`. Remove the old-server branches. Dedupe the CSS (dark tokens once, one panel class, one list class, no inline styles). Use SignalR events in place of the polling in PurgeList and AddDevicePanel. Fix the alert-colour bug. |
| C4 | Web UI minimal pass (mockups first) | One panel convention: a dialog for create, edit and delete, Cancel in one place, consistent primary labels. Cut the duplicated surfaces (usage on one page, problems in one place, credits once, a single "Add device" flow with the approve-code box and enrollments folded in). Put rare folder and device settings behind "Advanced". Trim the pills and meta lines on folder cards and device rows. Mock up Folders, Devices, Storage/Alerts and Account, then screenshot them. |
| D1 | Open-layout backups: design and implementation (added 2026-12-07; "implement, not just design" 2026-12-08) | Design doc first, then implementation in mergeable steps (D2 continues if needed). Write `docs/design/open-layout.md`: one layout for every mode (the live tree as real files, plain or encrypted per file with encrypted names; history, versions and snapshots deduplicated under `.async/`, reusing the repository's packs); files added on the storage side become part of snapshots; a configurable per-folder layout for phone media (e.g. `{type}/{yyyy}/{MM}`); converting old repository backups, plain to encrypted and back; adopting an existing Nextcloud folder in place. Settle "two copies vs on replace" for history. Bring the open questions to the user and iterate until approved. The user's requirements and answers are in `notes/open-layout-backups.md`. The implementation becomes its own series after the cleanup. |
| C5 | App code structure | One overlay stack in `ShellViewModel` (one host in `ShellView`). Merge the Photos and Collections VMs and views into one selection dialog. Model AddFolder as `FolderKind` + `SyncMode`, and stop matching on error-message text. Add a `RunBusy` helper and one shared local-folder chooser. Move the Android-only code into the Android head. Share the phone agent host, `NoAgentService` and `PairingLinkInbox`. Use default interface members for `ApplyTheme` and the start-at-login trio on phones. Remove the `IAgentSession` throwing defaults, the "older agent" branches, the unused members, the `Assets` include, the unused tokens, and the v0.1.6/iOS store migrations. Give the CLI one folder-printing path. `scripts/check-ios.sh` must pass. |
| C6 | App UI unification (mockups first) | Theme classes `Border.dialog` (Shadow token), `TextBlock.h3` and `notice` banners; remove the inline styles and the redundant `TextWrapping`. App.axaml takes its Fluent keys from the tokens, and the tray uses the palette. Fix the `BorderBrush` bug. Folder card: the main actions plus a "More…" menu, and one Choose/Change folder button. Labels match the web (modes, kinds, all alert kinds). Icons in one style. Settings trimmed (no Updates card on phones, one GitHub link, a single web-UI entry point plus the tray). Log filter becomes one level drop-down. Screenshots on desktop (Xvfb) and phone width. |
| C7 | End-to-end check and docs | Full stack in Docker. The smoke scripts that are left, `smoke-desktop.sh`, and the Android emulator smoke test if the machine allows it. **One** iOS CI run (`ios-ci/c7`), then delete the branch. Final AGENTS.md/README pass, release-notes summary, and a final report in `docs/orchestration/cleanup/`. |

Order: C1 → C2 → C3 → C4 → D1 → D2 → C5 → C6 → C7. C3 follows C1 because the UI drops branches for fields the server now always sends.

## Orchestrator setup (after approval)
1. Create the orchestrator worktree `.claude/worktrees/cleanup` on branch `cleanup`, from `main`. Merges themselves land in local `main` per project memory.
2. Commit `docs/orchestration/cleanup/{README,plan}.md` and `briefs/common.md`. Common rules:
   - machine limits (low RAM, one heavy job at a time);
   - the wake paragraph with this session's name and id;
   - mockups first for C4 and C6;
   - screenshots via SendUserFile;
   - never remove your own session or worktree.
3. Add a project memory file `cleanup-orchestration`, with a link in `MEMORY.md`. It holds your decisions above and a Progress list.
4. Write `briefs/task-c01.md` and start the C1 worker with `start-code-session` (same model and mode as this session).

## Verification (per task, by the orchestrator before merge)
- `node ~/.claude/tools/run.mjs dotnet build ASync.slnx` with no warnings.
- `dotnet test src/ASync.Tests` and `src/ASync.App.Tests`.
- For UI tasks: `npx tsc --noEmit -p tsconfig.app.json`, `npx eslint .` and `npm run build` in `src/async-ui`.
- `scripts/check-ios.sh` for C5 and C6.
- The worker's runtime checks are recorded in its report:
  - Docker stack plus `e2e-sync.cs` for C1 and C2;
  - screenshots in light and dark at 1280 and 390 px for C4 and C6;
  - `smoke-desktop.sh` for C5 and C6.
- After each merge: delete the worktree and branches (locally and on origin), `claude stop` the finished worker (never `claude rm`), and forward screenshots for the UI tasks.
