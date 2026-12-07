Task C4 (web UI minimal pass, mockups first) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout, especially "Mockups first". Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c04`
- **Branch:** `task/c04-web-minimal`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md` (the web UI findings);
  - `reports/task-c03.md`: the new building blocks are `components/ui` (Dialog, StatusPill, Feedback), the hooks `useResource`/`useAction`/`useDialogs`, `SettingsForm` and `SelectionFields`;
  - `docs/orchestration/notes/web-ui-style.md`;
  - all of `src/async-ui/src`.

## Goal
Make the web UI as minimal and consistent as the user asked: fewer sections, buttons, pills and explanatory lines, and one convention for where forms open. Every feature people need stays reachable. Rarely used settings move behind "Advanced", and duplicates go.

## Mockups first
Start with mockups, before any code. Mock up these views as they would look after this task:
- Folders: the list and an open folder card;
- the folder form (create/edit);
- Devices, with the add-device flow;
- Storage;
- Alerts;
- Account;
- Users.

Use the real tokens from `index.css` and realistic data, in light and dark, at 1280 and 390 px. Render them to PNG, send them with SendUserFile (display: render) and ask the user what to change. Several views can go in one round. Iterate until the user approves, commit the approved mockups under `docs/orchestration/cleanup/mockups/web-<view>/`, and only then implement.

## What to change (the starting proposal for the mockups; the user's answers win)
1. **One panel convention.**
   - Create, edit and delete open in a `Dialog` from C3. Large forms like the folder form can be a wide dialog or a full-width card, but always the same way.
   - Cancel goes in one place (the dialog footer, at the right next to the primary button).
   - Primary buttons get consistent labels: "Add …" for creating, "Save" for editing, and the action's verb for destructive actions.
   - Remove the "form at the top of the page, far from the card you clicked" pattern.
2. **Cut duplicate surfaces.**
   - Storage usage (`UsageSummary`) appears on one page only (Storage), and "Count again" in one place.
   - Open problems appear once: the Alerts page plus one compact pill or count in the sidebar or on the folder card, not a banner plus pills plus a page.
   - Credits once (Account or the sidebar footer, not three places). The version pill once.
   - The Account page holds the password form and credits; the identity card repeats the sidebar, so drop it.
   - Remove the separate "status" text line wherever a pill already shows the status (Storage, Alerts channels).
3. **Devices.**
   - One "Add device" flow (a dialog). It covers the phone/desktop QR and code, and approving a server or CLI device by code. The open enrollment codes are listed inside it.
   - The Version, Wake-ups and "Adds folders" columns and the long "Adds folders" explanation move into a device details dialog or row expansion, or are dropped if nothing needs them.
   - "Send wake-up" and "Reclaim…" go into a per-row "More" menu. The removed devices stay in a collapsed section.
   - Drop the look-only "Browse…" on Devices if the folder-device form's Browse covers the need. Say so in the mockup.
4. **Folders.**
   - Card meta trimmed: no "folder #id", no "added from" unless it matters, and the excludes count only in Advanced.
   - At most 2 pills per card and 1–2 per device row. Show the run conditions (Wi-Fi only, Charging, Battery not low, Paused) as one compact "Conditions" pill with a title, not four pills.
   - The CLI-command notices go. Point to the docs, or show the command only inside the dialog that needs it.
   - The recovery key has one entry point.
5. **Folder form.**
   - The type and kind are chosen once (one picker, not cards plus a select).
   - Name, storage, mode and encryption are visible. Everything else goes behind a collapsed "Advanced" section: the wait after changes, the full-rescan frequency, housekeeping (prune/verify/read-back), the 7 retention fields, versions/trash days and excludes. The retention fields could become a preset (Default / Keep more / Keep less) plus Custom.
   - The folder-device form shows the device, its local path and the conditions, with presets and ignores under Advanced.
6. **Alerts.** The "When to alert" rules (4 numbers) go under Advanced. "Fixed in the last 7 days" becomes a collapsed section.
7. **Storage.** The test lives inside the form, plus a single Test action in the row's More menu (not a separate button on every row).
8. **Users.** Drop the "Sign-in" column unless SSO is configured.
9. **Code-splitting** (C3's open item): lazy-load the pages and the heavy libraries (`qrcode.react`, SignalR) so the build has no chunk over 500 kB.

If the server exposes things nothing uses any more after these removals (DTO fields or endpoints only those UI parts used), remove them too. Check the apps and CLI first.

## Tests
- `npx tsc --noEmit -p tsconfig.app.json`, `npx eslint .` and `npm run build` are clean, with no chunk-size warning.
- `dotnet build` and `dotnet test` pass if the server changes.

## Runtime check
1. Run `docker compose up -d --build` and click through every changed view and flow:
   - create, edit and delete a folder, a storage back-end and an alert channel;
   - add a device;
   - the Advanced sections;
   - each More menu.
2. Screenshot every mocked view in the real app, in light and dark at 1280 and 390 px, and send them (SendUserFile, display: render).
3. Bring the stack down and prune what you built.

## Docs
- README's web UI walkthrough matches the new pages. Refresh any screenshots in `docs/screenshots` that show changed views.
- AGENTS.md: the web UI section.
- `RELEASE_NOTES.md`: one bullet listing what moved or went.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md.
