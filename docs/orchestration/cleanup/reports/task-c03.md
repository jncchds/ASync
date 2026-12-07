# Task C3 report: web UI foundations

Branch `task/c03-web-foundations` (from `cleanup` at 07eff0d). Commits:
- `51956c4` server: purge progress sends purge.changed; the admin user list carries a QuotaStatus
- `c453f70` server: a queued purge sends purge.changed too
- `a23163c` web: shared UI building blocks, one way to load data and run actions
- `8d5c40b` web css: tokens written once (light-dark), one panel, scroll-list, choice and hint class, dialog styles
- `a0b024e` web: vite config uses import.meta.dirname (no __dirname warning)
- `4008b01` docs: web UI code structure (components/ui, hooks, utils), purge events, AdminUserDto.Quota; release note
- `1e5f295` web: ignore tree rows on one line; 'is' for one file in Empty trash (both found during the runtime check)
- this report

The frontend refactor is one commit because its files depend on each other: smaller commits would not compile.

## What changed

### Building blocks (`components/ui/`, `hooks/`)
- `Dialog` (native `<dialog>`, showModal; Escape or a click beside it cancels), `ConfirmDialog` (`danger`, `typeToConfirm`),
  `PromptDialog` (`type` text/number/password, `validate`), shown one at a time by `DialogProvider` through
  `useDialogs().confirm/prompt` (promises). This is the one visible change.
- `StatusPill` (tone: neutral, accent, success, warning, danger), `Loading`, `Empty`, `ErrorMessage`.
- `useResource(fetcher, events, fallback)`: loads on mount, again on the named SignalR events and after a reconnect, and
  returns `{ data, error, reload, setData }`. `useAction(after?)`: `run(fn, {key, fallback})` with `busy`/`busyKey`/`error`.
- `useSyncEvents` now shares one hub connection for the page, opened while anything listens and closed 1 s after the last
  listener leaves. Otherwise every `useResource` would open its own connection. It emits `reconnected` after reconnects
  only, not on the first connect.

### Callers replaced
- All 10 `confirm()`/`prompt()` calls and PlainFileBrowser's click-twice confirms (Restore, Empty trash) are dialogs now:
  rename and remove a device, reclaim, detach from a folder, close the recovery key, remove storage or a channel, the
  quota prompt, the password prompt (password type, at least 8), restore, empty trash.
- The purge type-the-name step moved from DeleteFolderPanel and DeleteUserPanel into `ConfirmDialog.typeToConfirm`.
- Hand-built pills, Loading blocks, empty states and error paragraphs now use the ui components everywhere, including
  AppLayout's admin pill.
- Every page loads through `useResource` and runs actions through `useAction`: Folders, Devices, Storage, Alerts,
  AdminUsers, Account, ApproveDevice, plus DeleteUserPanel, SelectionFields and UsageSummary.

### Twins merged
- StorageBackendForm + AlertChannelForm → `SettingsForm<T>` (types, fields, defaults, Test with an optional `fill`).
  Storage keeps its own `StorageForm` wrapper (Shared box, SFTP fingerprint); Alerts keeps `ChannelForm` (Enabled box).
- MediaSelectionFields + CollectionSelectionFields → `SelectionFields` (kind Photos/Contacts/Calendars). It has one
  list component, and the "waking… up to 30 seconds" text appears once, as `wakingText()` in `utils/devices.ts`, also
  used by DeviceFolderPicker.
- The browsers' breadcrumbs and file table → `FileTable` + `Crumbs` (SnapshotBrowser, PlainFileBrowser files tab).
- The purge-confirm block → `PurgeOption`; the folder-conflict Reload block → `ConflictNotice`; the quota prompt →
  `askQuota` (Storage, AdminUsers).

### `api.ts`
- It holds the API only. UI helpers moved to `utils/devices.ts`, `utils/storage.ts`, `utils/alerts.ts`,
  `utils/folders.ts` and `utils/links.ts`.
- There is one `plural()` (`utils/format.ts`). `formatDay()` replaces the inline `toLocaleDateString()` calls, one
  `REPOSITORY_URL` replaces the copies, and both downloads share `startDownload`.
- 31 types used only inside `api.ts` are no longer exported. The section headings have even lengths.

### Old-server code, polling, the bug
- Old-server guards removed: `d.browse ?? 'Available'`, `!d.browse ||`, `!!d.mayAddFolders`, `?.conditions?.`,
  `?.excludes?.length ?? 0`, `changeDelaySeconds ?? 5`. The DTO fields are required in the types now.
- The `'Unsupported'` browse label and AdminUsers' `WARN_PERCENT` are gone. The server's `AdminUserDto.Quota`
  (`QuotaStatusDto`) decides the state.
- PurgeList: it used to poll every 2 s and take refresh counters from its parents. Now it uses
  `useResource(getPurges, ['purge.changed'])`. The server sends `purge.changed` on every 2-second progress write and
  when a job is queued (folder delete, account delete), both new.
- AddDevicePanel: it used to poll `getDevices` every 3 s. Now it gets the page's device list (reloaded on
  `device.status`) and shows the devices that were not there when it opened. Only a 5-second timer for the expiry
  countdown is left.
- Bug: Folders' device alert pill checked `kind === 'Overdue'`, so it was red for every other kind. It uses
  `alertTone(kind)` now (`isWarningKind` is replaced by `alertTone`).

### CSS
- The tokens are written once as `light-dark(light, dark)`, with `color-scheme: light dark` until `data-theme` is set.
  This replaces three blocks (light, dark, `prefers-color-scheme` copy).
- `.panel` replaces `.subform`, `.album-picker`, `.picker` and `.ignore-tree`. `.scroll-list` replaces `.album-list`,
  `.picker-list` and `.ignore-root`. `.choice` replaces `.type-option` and `.snapshot-item`. `.hint` replaces
  `.field-hint`, `.status-msg` and `.muted.small-text`. New: `.dialog*`, `.row-sub`, `.hint.grow`.
- Inline styles became classes: IgnoreTree's depth padding is now a nested-list indent, Devices' added-date line is
  `.row-sub`, FolderDeviceForm's hint is `.hint.grow`. Inline styles are left only for the meter width and the
  calendar colour.
- A scan finds no unused classes left. The only classes without a static use are built in template strings
  (`pill-${tone}`, `live-${state}`).

### Tidy
- Removed the "task NN" and "old debounce" comments, and the conflicting doc comments in Folders.tsx.
- AdminUsers' imports are at the top. The JSX IIFEs became components or variables: Devices' Browse/Reclaim/browsing
  panels (`WakeUps`, `ReclaimPanel`) and Folders' alert pill (`DeviceRow`).
- vite.config uses `import.meta.dirname`, which removes the build's `__dirname` warning.

### Removed
- Files: `components/StorageBackendForm.tsx`, `AlertChannelForm.tsx`, `MediaSelectionFields.tsx`,
  `CollectionSelectionFields.tsx`.
- Polling: PurgeList (every 2 s), AddDevicePanel's `getDevices` (every 3 s), and the refresh/purge counters threaded
  through Folders and AdminUsers.
- From api.ts: `isPurgeFinished`, `BROWSE_*`, the `'Unsupported'` availability, and 31 type exports.
- AdminUsers' `WARN_PERCENT`, `isWarningKind`, the duplicated dark-token blocks, 14 CSS classes, and
  `AdminUserDto.QuotaBytes`/`UsedBytes` (replaced by `Quota`).

## Line counts (`src/async-ui/src`, .ts/.tsx/.css)
6141 before, 6082 after. The commits touched 50 files: +2089 / −2145.

| File | Before | After |
|---|---|---|
| api.ts | 870 | 803 |
| index.css | 499 | 456 |
| Folders.tsx | 403 | 392 |
| PlainFileBrowser.tsx | 369 | 327 |
| Devices.tsx | 293 | 273 |
| StorageBackendForm + AlertChannelForm | 207 + 158 | SettingsForm 150 (+ Storage 138→165, Alerts 198→213) |
| Media + CollectionSelectionFields | 131 + 150 | SelectionFields 187 |
| SnapshotBrowser.tsx | 137 | 108 (+ FileTable 60, shared) |
| AddDevicePanel.tsx | 121 | 109 |

New shared code: about 330 lines (ui 4 files, 4 hooks, 4 utils, FileTable, PurgeOption, ConflictNotice). That is why
the net drop is small. The gain is in copies removed and one way of doing each thing.

## Tests
- `npx tsc --noEmit -p tsconfig.app.json`, `npx eslint .` and `npm run build`: clean. The build's one remaining
  warning, about a chunk over 500 kB, predates this task (see open items).
- `dotnet build ASync.slnx`: 0 warnings, 0 errors.
- `dotnet test src/ASync.Tests` with the PostgreSQL/storage test containers: **744 passed, 0 skipped, 0 failed**.
  New and changed tests: `Progress_is_saved_and_tells_the_requester`, `Deleting_an_account_…` (asserts the queued
  `purge.changed`), `ApiQuotaTests` (asserts `Quota`). I brought the test containers down afterwards (`down -v`).
- I did not add a UI test framework, as the brief asked. So the new frontend helpers (`plural`, `parseQuota`,
  `alertTone`, `useResource`/`useAction`) have no unit tests: they were checked at runtime only.

## Runtime check (Docker, `docker compose -p c03 up -d --build`, headless Chrome over CDP at 1280 px)
Verified by clicking through, with no page exceptions or console errors at any step:
- First account, Storage: added a Server-disk back-end with Test ("Connection works"), Edit, and the row Test.
- Users: created a user. The quota prompt refused "lots" and saved 100 GB; the row shows "0 B of 100 GB" from the
  server's `Quota`. The password prompt (masked) refused a short password and set a long one; login with it via the
  API returned 200.
- Devices: *Add device* → *Make code*. A real `async-cli` agent (the `async-cli:e2e` image) enrolled with that code,
  and the panel showed "Added: docker-agent" and the new row with no polling. *Browse…* opened the merged picker panel
  and listed `/data`. *Rename* refused a blank name and renamed. *Remove* asked first (dark screenshot), and the device
  moved to "Removed devices"; its folder row then showed *Removed device* / *Move to…*.
- Folders: created Backup and Two-way folders with the `.choice` cards. Closing the recovery key asked first. Attached
  the agent: the ignore tree with nested folders (pattern added), presets, and live updates on the rows after its
  syncs. *Sync now* worked. Detach asked first.
- Snapshot browser: opened the snapshot and the directory. A file download (exactly 300,000 bytes) and a ZIP download
  were both served (200, attachment).
- Files browser: Versions (1) → history → Restore asked in a dialog and restored. In Trash, the download served the
  deleted file's content, and *Empty trash* asked with a danger button, then emptied.
- Delete with stored data: the dialog's button stayed disabled until "Docs" was typed. The purge then showed in the
  list on its own (Done, 3 files).
- Alerts: added a webhook channel through `SettingsForm`. Its Test reported the DNS failure; Edit reloaded the values;
  Remove asked first. The rules form saved, and the value survived a reload.
- Photo and collection selection: an Android stand-in (a node script: ECDSA key, enroll, challenge, token, then the
  app's `PUT /api/sync/media/albums` and `/collections` reports) gave the merged `SelectionFields` real lists. For a
  Photos folder: the "Reported … ago" pill, Refresh keeping a ticked album, and saved as "1 album: Camera". For a
  Calendars folder: colours, read-only, *Events since*, refusing to save with nothing ticked, and saved as
  "1 calendar: Personal · events of the last year". The live (phone online) branch was not exercised, because there
  was no real phone.
- Light and dark: Folders, Devices and the dialogs, from the single token set.
- Two defects found and fixed (`1e5f295`):
  - The ignore tree's names wrapped one letter per line, because the checkbox took the global `input { width: 100% }`.
    The markup and rules are the same on main, so this predates the task. Fixed in CSS and rechecked in the running
    stack.
  - My "1 file are deleted" wording in Empty trash.

Only compiled, not seen at runtime:
- the alert pill colours (`alertTone`), since no alert was raised;
- Reclaim (needs two devices on one system);
- AdminUsers' quota warning state;
- the Contacts variant of `SelectionFields` (same component as Calendars);
- the device-code approval page;
- the theme before the script runs.

Screenshots were sent to the user with SendUserFile: the quota prompt, the type-to-confirm and the dark confirm
dialogs, Folders in light and dark, Devices, the album picker and the ignore tree.

Afterwards I brought the stack down with `down -v`, removed the agent container and the `c03-async-server` image,
pruned the Docker build cache (6.3 GB; note this clears all unused build cache, not only this build's), and ran
`dotnet build-server shutdown`.

## Decisions
- `formatDay` was added for date-only displays, instead of turning them into date and time.
- `error-text` is kept only for coloured inline statuses (last sync, a row's Sync-now error). Error messages use
  `ErrorMessage` (`.error-msg`).
- The type-to-confirm step lives in `ConfirmDialog`, not in the delete panels.
- `reconnected` is not emitted on the first connect; otherwise every resource would load twice.
- `useResource` holds its fetcher in a ref and takes no deps. Components that need a different fetcher are keyed.
- `canBrowse`, `wakingText` and the shared `startDownload` were added, since each removes two or more copies.
- AddDevicePanel derives "joined" from the page's list instead of subscribing itself. The page already reloads on
  `device.status`.
- `MediaAccess 'Unsupported'` stays: it is a phone's current photo-permission value, not the removed browse label.

## Open items
- The build warns about a JS chunk over 500 kB, which predates this task. Code splitting, for example lazy pages or
  lazy-loading `qrcode.react`/SignalR, would be its own small task.
- No frontend unit tests, by the brief's decision. If a framework is ever added, `utils/format.ts`,
  `utils/storage.ts` (`parseQuota`) and `utils/alerts.ts` (`alertTone`) are the first candidates.
