# Task C4 report: web UI minimal pass (mockups first)

Branch `task/c04-web-minimal` (from `cleanup`), pushed. Commits:
- `c81478b` docs(c4): approved web UI mockups (`docs/orchestration/cleanup/mockups/web-*`, user answers in `web-shared/README.md`)
- `e8606a6` web: minimal pass (forms in dialogs, ⋯ menus, Advanced sections, one Add device flow, lazy pages; three unused DTO fields removed)
- `fa36ef0` web: result-only dialogs end with Done alone; Direction on its own row; no Loading after a failed snapshot list
- `a9c41d2` docs(c4): README walkthrough, AGENTS web UI sections, release note, refreshed web screenshots
- this report

## What changed
- **One panel convention:** create, edit and delete open in a `Dialog` (wide for big forms). The footer has an optional
  `extra` on the left (Test, Copy), then Cancel, then the primary button, labelled *Add …*, *Save* or the verb.
  `cancelLabel={null}` leaves Cancel out for dialogs whose only way out is *Done*. New `MoreMenu` (⋯, fixed-position,
  destructive items last) and `details.advanced` for rarely changed settings.
- **Folders:** cards with at most two pills: the type (plus encryption) and one health state (Not set up yet / Verify
  failed / Freeing space failed / No recovery key / Verified / Not verified yet). Device rows have one state pill and a
  Conditions pill. ⋯ holds Recovery key… and Delete folder…; a device row's ⋯ holds Remove from folder…. The snapshot
  and file browsers open inside the card. No problems banner, no usage card, no CLI notices.
- **Folder form:** one type picker (6 types) shown only when creating. Name and Sync every are always shown; storage,
  directory and encryption only when creating. Everything else is under Advanced: timing, full reads, retention presets
  (Default / Keep more / Keep less / Custom), housekeeping, versions and trash, excludes, and taking over earlier backups.
- **Folder-device dialog:** preset and ignore tree under Advanced; the picker sits inside the dialog.
- **Devices:** columns Name / Platform / Last seen (Online/Asleep pill); Rename plus ⋯ (Details…, Send wake-up, Reclaim…,
  Remove…). One *Add device* dialog covers make a code, a reusable code (Advanced), approve a code a server shows, and
  open codes. *Details…* holds the version, added date, wake-ups and *May add folders*.
- **Storage:** usage only here (admins' Count again counts everyone). Health is a pill with the relative time and error
  in its tooltip. Edit plus ⋯ (Test now, Quota…, Remove…); Test in the form footer.
- **Alerts:** channel pill (Off / Delivered / Failing); Edit plus ⋯ (Send test, Remove…); fixed problems collapsed;
  the rules under *Advanced: when to alert*. The sidebar's Alerts link shows the open-problem count.
- **Users:** *Add user* dialog; columns User / Role (+SSO) / Storage / Created; Set password, Quota, ⋯ (Make admin/user,
  Delete…). The Sign-in column is gone.
- **Account:** password card plus Credits. The credits line appears only under the sign-in card; the version pill
  appears once, in the sidebar.
- **Code splitting:** every page but Login is `React.lazy`; qrcode.react and SignalR are loaded with `import()`. The
  largest chunk is 338.6 kB (it was over 500 kB).
- **Server:** removed `AdminUserDto.HasPassword`, `AlertSettingsDto.PushMode` (and `AlertService`'s `PushSettings`
  parameter) and `FolderDto.AddedFromDevice`. Nothing read them: not the web UI, the apps or the CLI (checked by grep).
  `Folder.CreatedByDeviceName` stays in the database, unused by any DTO (dropping it needs a migration, left for C-series
  DB cleanup).

### Removed
AddDevicePanel, DeleteFolderPanel, RecoveryKeyPanel (replaced by *Dialog versions); DeleteUserPanel was renamed to
DeleteUserDialog; `ConfirmDialog.typeToConfirm`; `BROWSE_LABELS`; the Devices approve-code card, enrollments card,
"Adds folders" column and Browse…; the Folders problems banner, usage card, intro hint, e2e CLI notice,
missing-recovery-key notice, maintenance notices and two maintenance pills; Storage's hint, quota pill and meter on
cards and "Checked x ago" line; Alerts' hint and status lines; Users' Sign-in column and "Count storage again"; the
sidebar credits; the Account identity card; the "added from <device>" note; dead CSS (`.sidebar-credits`,
`.add-device`, `.delete-panel`, `actions-cell.wrapping/stacked`); the three DTO fields above.

## Line counts
`src/async-ui/src` (ts, tsx, css): **6085 → 6002** (+1109 / −1192 over 33 files).

## Tests
- `npx tsc --noEmit -p tsconfig.app.json`: 0 errors. `npx eslint .`: clean. `npm run build`: no chunk warning.
- `dotnet build ASync.slnx`: 0 warnings, 0 errors.
- `dotnet test src/ASync.Tests` with the backend containers (PostgreSQL, S3, SFTP, SMB): **744/744 passed**.
- `dotnet test src/ASync.App.Tests`: **377/377 passed**.

## Runtime check (Docker)
`docker compose up -d --build` with a Local storage root on a volume. I seeded data through the API: an admin, a second
user, two server-disk back-ends (one shared), four folders (two-way, backup, mirror, e2e backup), two `async-cli` agents
enrolled with one-time codes (one left running, so it shows Online), two alert channels and a reusable code. Headless
Chrome then clicked through the UI:
- folder create → recovery key shown → edit/rename → ⋯ Delete folder… → gone;
- storage create with Test ("Connection works") → edit → ⋯ Test now → ⋯ Remove… → gone;
- alert channel create → edit → ⋯ Send test / Remove… → gone;
- Advanced sections (folder form, device dialog, Add device, alert rules);
- every ⋯ menu (folder, device row, device, storage, channel, user);
- Add device → Make code (QR), Details…, Rename, Recovery key…, folder-device dialog with Browse (an online agent's
  listing), snapshots and files, Delete user dialog.

All 25 views were shot at 1280 and 390 px, light and dark (100 shots), and sent to the user as contact sheets. 17
README screenshots were refreshed. The stack is down, its volumes are removed and the image and 2.4 GB of build cache
are pruned (the leftover `async-cli:e2e` image was removed too; `scripts/e2e-sync.sh` rebuilds it).

Only compiled, not clicked: Send wake-up (no push device), Reclaim… (no reinstall), Quota… dialogs, SSO-only accounts,
the photos, contacts and calendars folders (they need a phone).

## Decisions
- Recovery-key and Add-device result views end with *Done* alone (`cancelLabel={null}`).
- Mirror's Direction sits on its own row in the device dialog (three columns cut the select's text).
- SnapshotBrowser no longer shows Loading next to "Could not load the snapshots" (an older bug, found while testing).
- Screenshots of the phone-only folder kinds (`light-18/19/20`, `phone-18/20`) were not retaken.

## Open items
- `docs/screenshots` for photos, contacts and calendars still show the old folder form and device dialog; retake them
  with a phone or emulator.
- `Folder.CreatedByDeviceName` is now write-only: drop it with a migration, or show it again somewhere.
- **From the user, for the orchestrator:** D1 must implement the idea in a logical way.
