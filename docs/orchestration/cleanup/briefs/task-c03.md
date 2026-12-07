Task C3 (web UI foundations) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c03`
- **Branch:** `task/c03-web-foundations`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md` (the web UI findings);
  - `reports/task-c01.md` (C1 removed some routes and made the device capability fields required);
  - `docs/orchestration/notes/web-ui-style.md`;
  - all of `src/async-ui/src`.

## Goal
Give the web UI one shared set of building blocks and one way to load data, run actions, confirm, prompt and show status. Then rewrite the pages onto them, merge the twin components, and remove the code that guards against older servers.

This task changes **code structure, not layout**: pages keep their sections and order. C4 does the visible minimal pass, mockups first. Replacing native `confirm()`/`prompt()` with an in-page dialog is the one visible change expected here. Style the dialog with the existing tokens (the family look: cards, pills, the plum/fuchsia palette).

## Scope
The survey line numbers date from 2026-12-07; check them before relying on them. Commit each step.

1. **Shared components** in `src/components/ui/` (or a similar single place):
   - `Dialog`, `ConfirmDialog` (with an optional "type the name to confirm" mode for destructive actions) and `PromptDialog`. The prompt dialog takes an input type, validation, and a password mode with no plain-text display.
   - `StatusPill(tone, text, title?)`.
   - `Loading`, `Empty` and `ErrorMessage` (one error style; drop `error-text` and `notice danger` used as errors).
   - Replace every caller:
     - the 10 `confirm()`/`prompt()` calls: `Folders`, `Devices` (rename), `Storage` (shared quota), `Alerts`, `RecoveryKeyPanel`, `AdminUsers` (password, quota);
     - the click-twice confirms in `PlainFileBrowser`;
     - the hand-built pills: HealthPill, MaintenancePill, QuotaPill, the PurgeList STATUS map, and the channel, incident and push/browse pills;
     - about 18 hand-written `Loading…` blocks;
     - the 5 empty-state forms.
2. **Hooks.**
   - `useResource(fetcher, events[])`: load, error, reload, and reload on the named SignalR events. It replaces the load/`useSyncEvents`/error pattern in `Folders`, `Devices`, `Storage`, `Alerts` and `AdminUsers`. It should also remove the overlapping `loadIncidents`/`load`/`loadChannels` in Alerts.
   - `useAction`: busy, error, `run(fn)` that reloads afterwards. It replaces the ~15 try/catch wrappers and the repeated busy/error submit pattern.
   - Errors belong to the action that failed, not to one page-wide string, where this is cheap.
3. **Merge the twin components.**
   - `StorageBackendForm` + `AlertChannelForm` → one typed-settings form: type picker, fields, secret "stored" placeholder, test, save.
   - `MediaSelectionFields` + `CollectionSelectionFields` → one list-selection component. Keep the "waking… up to 30 seconds" text once.
   - The breadcrumbs and file table shared between `SnapshotBrowser` and `PlainFileBrowser`.
   - The purge-confirm block shared between `DeleteFolderPanel` and `DeleteUserPanel`.
   - The folder-conflict "Reload" block (`FolderForm`, `FolderDeviceForm`).
   - The quota prompt and parsing (`Storage`, `AdminUsers`).
4. **`api.ts` is API only.**
   - Move the UI helpers into `utils/`: `BROWSE_LABELS`/`BROWSE_HINTS`, `describe*`, `collectionCountText`, `EVERYTHING`/`ALL_COLLECTIONS`, and the plural/count helpers. Make one `plural()` and use it instead of the ~15 inline ternaries.
   - Use `formatDate` instead of inline `toLocaleDateString()`.
   - Keep one `REPOSITORY_URL`.
   - Drop `export` from types used only inside `api.ts`.
5. **Remove the old-server code.**
   - The `?.`/`??` guards for fields the current server always sends: `api.ts` `browse?`/`mayAddFolders?` and others, `Devices`, `FolderDeviceForm`, `Folders` (`?? 5`, `d.excludes?`). Check each field against `ASync.Contracts` before removing a guard.
   - The dead `'Unsupported'` `BrowseAvailability` label: the server no longer sends it (C1). Check the enum in Contracts.
   - Remove `AdminUsers`' client-side quota state (`WARN_PERCENT`). Use the server's `QuotaStatus`.
6. **Live updates, not polling.**
   - `PurgeList` (every 2 s) and `AddDevicePanel` (`getDevices` every 3 s) should use SignalR events.
   - If the server sends no event for purge progress, add one in the hub/notifier. That is a small server change; keep it minimal and tested.
7. **Bug.** `Folders.tsx` ~313 colours alerts with `kind === 'Overdue'`. Use `isWarningKind`, or let `StatusPill` take the alert kind.
8. **CSS (`index.css`).**
   - Write the dark tokens once (the `[data-theme]` block and the `prefers-color-scheme` block share one definition, for example through a selector list).
   - One panel class replaces `.subform`, `.album-picker`, `.picker` and `.ignore-tree`.
   - One scroll-list class replaces `.album-list`, `.picker-list` and `.ignore-root`.
   - One selectable-card class replaces `.type-option` and `.snapshot-item`.
   - One muted-hint class replaces `.hint`, `.field-hint`, `.status-msg` and `.muted.small-text`.
   - Move inline styles into classes (`IgnoreTree`, `Devices`, `FolderDeviceForm`); dynamic widths stay inline.
   - Delete classes nothing uses afterwards.
9. **Tidy.**
   - Remove the "task NN"/"old debounce" comments and the conflicting doc comments (`Folders.tsx` ~58).
   - Move the imports out of the middle of `AdminUsers.tsx`.
   - Replace the IIFEs in JSX with small components or variables.

Out of scope: layout changes, removing sections or settings (C4 does that), and the app.

## Tests
- `npx tsc --noEmit -p tsconfig.app.json`, `npx eslint .` and `npm run build` must be clean.
- If the UI has no unit-test setup, don't add a framework just for this. Say so in your report.
- `dotnet build`/`test` must pass if you touch the server (step 6).

## Runtime check
1. Run `docker compose up -d --build`, sign in, and click through every page:
   - each dialog: confirm, prompt, type-to-confirm;
   - each merged form: add and edit a storage back-end and an alert channel, use "Test";
   - the photo and collection selection;
   - snapshot and plain-file browsing and downloads;
   - live updates (a purge, adding a device).
2. Take 1280 px screenshots of a dialog and of 2–3 pages in light and dark (`scripts/web-shot.mjs` may help). Send them with SendUserFile (display: render), so the user sees the dialog style.
3. Bring the stack down and prune what you built.

## Docs
- AGENTS.md: the web UI structure (components/ui, hooks, utils).
- README: only if something visible changed.
- `RELEASE_NOTES.md`: one bullet.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md.
