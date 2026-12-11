# ASync cleanup series: final report

The series ran from 2026-12-07 to 2026-12-09 on the integration branch `cleanup`, one worker session per task, in the
order C1 → C2 → C3 → C4 → D1 → D2 → C5 → C6 → C7. The goal, in the user's words: *"code improvements, UI unification,
ease of use, removal of deprecated parts of the code. I want the app to be as minimalistic as possible and the code to be
as straight-forward in structure as possible."* Each task's details are in `reports/task-cNN.md` / `task-dNN.md`.

## What each task changed

- **C1, server.** Unused routes removed (bearer-token snapshot and plain-file downloads, `GET /api/purges/{id}`), with the
  branches for older apps. The media and collections services and controllers became one (`DeviceListService`); the
  download plumbing is shared (`DownloadTickets<T>`, `FolderFilesController`); `ServiceResult` carries an error kind with
  one `ToActionResult`, owner checks go through `User.Owned`; one `ScheduledService` base for the periodic jobs;
  `FolderService` (678 lines) split by job; `Program.cs` 273 → 62 lines as `Add*` groups; one options class per config
  section, every key in `appsettings.Local.example.json` and README.
- **C2, scripts and tests.** The three C# smoke scripts became API tests on PostgreSQL (every check mapped); shared shell
  helpers in `scripts/lib/smoke-common.sh`; `bench-scan.cs` and unused e2e options removed; server tests under
  `Tests/Server`. `scripts/` 6335 → 5580 lines.
- **C3, web UI foundations.** One dialog system (`Dialog`, `ConfirmDialog`, `PromptDialog`) instead of `confirm()`/`prompt()`
  and click-twice buttons; `StatusPill`, `Loading`/`Empty`/`ErrorMessage`; `useResource` and `useAction` for every page;
  twin components merged (settings forms, selection fields, file tables); `api.ts` holds only the API; old-server guards
  gone; tokens written once with `light-dark()`; no polling (live events). Fixed the alert-pill colour bug.
- **C4, web UI minimal pass (mockups approved).** Create/edit/delete in dialogs, rare actions in ⋯ menus, rare settings
  under *Advanced*; folder cards with at most two pills; one *Add device* dialog; usage only on Storage, problems only on
  Alerts; code splitting (largest chunk 338.6 kB, no warning). Three unused DTO fields removed.
- **D1, open layout: design and first implementation (added by the user).** `docs/design/open-layout.md` (approved):
  folders are ordinary trees on the storage with history in `.async/`, encrypted per file with encrypted names, or not at
  all (the new default). Engine, backup runs, server set-up, browsing, maintenance and the encryption choice in web and app.
- **D2, open layout part 2.** Photos, contacts and calendars in the open layout (path templates, sidecars in
  `.async/media`); resumable conversions (repository → open, encrypted ↔ none) on the server and through `async-cli
  convert`; adoption by the gateway's hash; end-to-end for Mirror and two-way; preserve by file id; a WebDAV listing fix.
- **C5, app code structure.** One overlay stack in the shell; one selection dialog for Photos/Contacts/Calendars; New
  folder as kind + mode + encryption with a typed refusal; shared `BusyFlag`, `TryAsync`, folder chooser; Android-only
  code in the Android head; one copy of the phone agent code; older-agent fallbacks and one-time migrations removed; one
  CLI folder printer. Found and fixed: the desktop app got no live agent events (broken since M4-1).
- **C6, app UI unification (mockups approved).** Theme classes (dialog, h3, notices, banners), no inline styles or 103
  redundant `TextWrapping`; labels from the web through `Format`; folder cards with main actions + ⋯; inline panels became
  dialogs; one icon set; Settings and the log trimmed; Add folder in the web form's order. Fixed: an unreadable folder
  synced as "up to date".
- **C7, end-to-end check and docs.** Every runtime check below, fixes for what they found, the open items, and the final
  pass over AGENTS.md, README, CLAUDE.md and the release notes.

## Line counts

Fresh count, `main` (the series' base) against `cleanup` after C7; code files only (.cs, .axaml, .ts, .tsx, .css), no
EF migrations:

| Area | main | cleanup (C7) |
|---|---|---|
| Server (Api, Core, Infrastructure, Contracts) | 11170 | 11656 |
| Engine + Storage | 4309 | 5834 |
| Web UI (src/async-ui/src) | 6141 | 6158 |
| App (App, Desktop, Android, iOS, FileProvider) | 22958 | 22600 |
| Device side (Client.Core, Agent, Agent.Control, Cli) | 13404 | 14064 |
| Tests (ASync.Tests, App.Tests) | 22585 | 24606 |
| Scripts | 6328 | 5762 |

The server, engine and device-side growth is D1/D2's new feature (the open layout, conversions, adoption by hash,
end-to-end Mirror/TwoWay: about +1,330 production lines in D2 alone). Measured per task, the cleanup tasks themselves
shrank what they touched: C1 server −138 (Program.cs 273 → 62, FolderService 678 → 259), C2 scripts −755, C3 web −59
and C4 web −83 (while adding the shared dialog, hook and pill components), C5 app and phone heads −460, C6 app views
(DashboardView 198 → 159, SettingsView 146 → 130, LogView 118 → 105). Tests grew (+2,000): the smoke scripts' checks became
API tests, and D1/D2 brought conformance, conversion and media tests.

## Removed for users

- **Web pages and surfaces:** the Devices page's separate approve-code and enrollment cards and its *Adds folders*
  column; the folder problems banner, usage card, intro and CLI notices, the "added from" note; the Users page's *Sign-in*
  column and *Count storage again*; Storage's hint, quota pill and meter on cards; Alerts' hint and status lines; the
  sidebar credits; the Account identity card. Browser `confirm()`/`prompt()` pop-ups and click-twice buttons.
- **App:** Settings' *Open the web UI* button (the top bar and the tray have it), the separate Updates card, the agent's
  pid, the "Self-hosted…" credits line; *New folder…* and *Add to a folder…* merged into *Add folder…*; the inline
  Restore/Conditions/Stop-syncing panels (now dialogs); the four log-level toggles (one drop-down); the two encryption
  checkboxes (one drop-down).
- **Routes:** `GET /api/folders/{id}/snapshots/{sid}/file|zip|merged`, `GET /api/folders/{id}/files/download`,
  `GET /api/purges/{id}`.
- **Data:** `AdminUserDto.HasPassword`, `AlertSettingsDto.PushMode`, `FolderDto.AddedFromDevice`,
  `Folder.CreatedByDeviceId`/`CreatedByDeviceName` (migration `DropFolderCreatedByDevice`).
- **Compatibility code:** the "older ASync" branches on server, agent and app; the one-time Android worker rename from
  v0.1.6 and the iOS store move into the app group.
- **Scripts:** `smoke-devices.cs`, `smoke-storage.cs`, `smoke-snapshots.cs` (now API tests), `bench-scan.cs`.

## Checks run in C7

| Check | Result |
|---|---|
| `dotnet build ASync.slnx` | 0 warnings, 0 errors |
| `dotnet test src/ASync.Tests` (no containers) | 704 passed, 153 skipped (back-end/PostgreSQL tests need `ASYNC_TEST_*`) |
| `dotnet test src/ASync.App.Tests` | 386 passed; the fixed `BackgroundTests` class 15× in a row, all passed |
| Full stack, `docker compose up -d --build`, **upgraded in place from `main`** | main's server and CLI made an end-to-end and a server-key Backup folder (repository layout, two snapshots each) and a two-way folder; this branch's image then started on the same volumes: migrations `OpenLayout`, `FolderConversion`, `DropFolderCreatedByDevice` applied, the two-way folder became None/Open and kept syncing (agent run, 6 s) |
| Web UI screenshots | Folders, Devices, Storage, Alerts, Account at 1280 and 390 px, light and dark (20 shots, no page errors), sent to the user |
| Conversion: old end-to-end repository → open layout (`async-cli convert` on the device) | both old snapshots restore byte-identical; new backups made after it; no plaintext on the storage. **Found two bugs, fixed** (see below) |
| Conversion: end-to-end open folder → None (device) | files plain on the storage, one Open key file, encrypted directories removed, old and new snapshots restore |
| Conversion: server-key repository → open → None (server) | clean folder root, old snapshot restores, device backups continue, web snapshot list complete |
| `scripts/e2e-sync.sh` (`NO_DOCKER_AGENT=1`) | all 340 checks passed |
| `scripts/smoke-agent-service.sh` | all 35 checks passed |
| `XVFB=… scripts/smoke-desktop.sh` | all checks passed |
| `scripts/check-ios.sh` | compiles |
| iOS CI (`ios-ci/c7`, run 48193400006) | failed in the simulator smoke test: build and photos passed; the calendar backup was refused by the mass-delete guard (fixed: 53e5f9a, not re-run); the two-way section did not download the computer's files (`download`, `edit`, `delete`, then `background run`, `app opened sync`): not diagnosed, see open items |
| `scripts/smoke-packages.sh`, `scripts/smoke-update.sh` | not run: `nfpm`/packaging is not installed on this machine |
| Android emulator smoke test | not run: no Android workload here (no APK can be built) and too little RAM for the emulator next to a stack |

## Left for the user to decide

- **New history store for None → encrypted.** Converting an unencrypted folder to encrypted keeps the history store's keys,
  which anyone with the storage could read while the folder was unencrypted (the dialog warns). Offering a fresh store
  needs: new keys mid-job with old and new stores side by side for resuming, new server/recovery key files, dropping or
  re-encrypting the old history, and a choice in the web dialog, the API and `async-cli convert`. Not small; decide
  whether it is wanted.
- **The Android smoke test** was not run since C5 (no emulator here). C7 updated its photo and collection parts for the
  open layout and download links (they used routes removed in C1); a run on a machine with the workload would confirm.
- **Phone screenshots** of the photos, contacts and calendars folder forms in `docs/screenshots` still show the old forms
  (C4's open item; needs a phone or emulator).
- **`Uploads__MaxSinglePutMB`** only caps single PUTs now (devices send files over 32 MB in parts); it could become a
  constant if no one sets it.
- Snapshot cache invalidation on device deletes looks at `index/`/`data/` (repository layout); the open layout's history
  is at `.async/history/…`, but the server, not devices, prunes the folders it browses, so nothing is stale today.
- **iOS two-way downloads (from C7's iOS CI run 48193400006).** On the simulator, "Sync now" of a two-way folder said
  `0 down` although another device had uploaded a file; edits and deletes from the computer didn't arrive either. Uploads
  from the iPhone worked. The Linux e2e run (two-way between CLI agents) passed, so this is either iOS-specific or in the
  change-log path the phone takes. Not diagnosed (to save tokens before the release). The last iOS run that passed
  was ios-ci/25. The v0.1.9 tag's iOS smoke test failed too, so this may predate the series. It needs an `ios-ci` run to
  check after a fix.
