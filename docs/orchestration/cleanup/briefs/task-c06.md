Task C6 (app UI unification) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c06`
- **Branch:** `task/c06-app-ui`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md` (the app findings);
  - `reports/task-c04.md` and `mockups/web-*`: the web UI's minimal pass, which the app now follows in wording and in what it leaves out;
  - `reports/task-c05.md`: the app's new structure (overlay stack, `SelectionView`, shared helpers);
  - `reports/task-d01.md` and `reports/task-d02.md`: the encryption choice and path templates in the app;
  - AGENTS.md's app sections, `src/ASync.App` (views, `Theme/`, `App.axaml`), `src/ASync.App.Desktop` (tray).

## Goal
The desktop and phone app look like one product with the web UI: the same palette and wording, one dialog style, fewer buttons per card, a shorter Settings page. **Mockups first:** the user approves each changed screen before you build it.

## Step 0: mockups
- Before changing any view, make mockups of every screen you will change, in light and dark, at desktop width (about 1000 px) and phone width (390 px):
  - the folder list and folder card (main actions plus "More…");
  - New folder;
  - Settings;
  - Log;
  - one dialog (for example Unlock or the selection dialog), showing the shared dialog style.
- Mockups go in `docs/orchestration/cleanup/mockups/app-<view>/` (HTML like C4's, or PNGs).
- Send them to the user with SendUserFile, and ask what to change. Wait for the answer before building. If the user doesn't answer, wake the orchestrator and wait; don't build unapproved screens.

## Scope
Commit each step.

1. **Theme.**
   - Add theme classes for the things written inline now:
     - `Border.dialog` (with a `Shadow` token, in place of the 6 copied shadows);
     - `TextBlock.h3`;
     - `notice` banners (info / warning / error).
   - Replace the inline styles with them.
   - Remove `TextWrapping` where the theme or the control already wraps (about 103 places); keep it only where it changes the result.
   - App.axaml takes its Fluent keys (accent, backgrounds, borders) from the tokens, and the tray icon and menu use the palette.
   - Fix the bug: `{DynamicResource Border}` where `BorderBrush` is meant (it was in `PhotosView`/`CollectionsView`, now likely in `SelectionView`).
   - Remove the tokens nothing uses afterwards.
2. **Folder card.**
   - Keep the main actions visible (for example Sync now / Open). Put the rest behind one "More…" menu.
   - Have a single Choose/Change folder button.
   - Use the same status pill wording and colours as the web `StatusPill`.
3. **Labels match the web:** sync modes, folder kinds, encryption choices, and every alert kind (`Format.Alert` lacks the quota and storage alerts). Share the wording through one place (`Format`).
4. **Icons:** one style and size throughout (one icon set, one stroke weight).
5. **Settings trimmed:**
   - no Updates card on phones;
   - one GitHub link;
   - a single "Open web UI" entry point (plus the tray on desktop);
   - remove settings the user can't act on, and list the removals in your report.
6. **Log:** the level filter becomes one drop-down (Debug / Info / Warning / Error) in place of the current toggles.
7. **New folder** follows the web form's order and wording, with the rare options behind "Advanced", as C4 did on the web.

## Known bug to fix
smoke-desktop's "a failing folder notifies" fails on `cleanup`: an unreadable (`chmod 000`) two-way folder syncs as "up to date" when it should fail and notify. It probably comes from the open-layout work (D1/D2) in the engine or agent. Find the cause and fix it with a regression test, as its own commit, so smoke-desktop passes in full.

## Tests
- `dotnet test src/ASync.App.Tests` and `src/ASync.Tests` pass. Update the view tests the changed screens break, and add tests for the "More…" menu commands and the log-level filter.
- `scripts/check-ios.sh` and `scripts/check-android.sh` pass. Don't push `ios-ci/**`; C7 runs the iOS CI once.

## Runtime check
- `XVFB=… scripts/smoke-desktop.sh` passes in full, with `SCREENSHOTS=` set.
- Send the user screenshots of the changed screens, light and dark, desktop and phone width (an Avalonia.Headless render at 390 px is fine for the phone).
- Bring everything down and prune.

## Docs
- AGENTS.md: the app's theme classes and where the shared wording lives.
- README: the app's screenshots or descriptions if they changed.
- `RELEASE_NOTES.md`: one bullet for the new look and one for the bug fix.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
