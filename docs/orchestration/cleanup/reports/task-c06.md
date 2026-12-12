# Task C6 report: app UI unification

Branch `task/c06-app-ui` (from `cleanup`), worktree `.claude/worktrees/task-c06`.

## Commits

| Commit | What |
|---|---|
| `b2d45f7` | docs(c6): app mockups, round 1 (`docs/orchestration/cleanup/mockups/app-*`, 1000/390 px, light/dark) |
| `0c81188` | docs(c6): mockups approved ("I trust your judgement"; GitHub link stays in About, version pill plain) |
| `3ecf25c` | fix(sync): a folder whose root became unreadable fails instead of syncing as up to date (+ regression test) |
| `ddb6b7e` | refactor(app): theme classes for dialogs, h3, notices and banners; Fluent keys from the tokens |
| `edfebea` | refactor(app): the web UI's labels through `Format` |
| `05f30da` | feat(app): folder cards with main actions + ⋯ menu; dialogs, icons, Settings and Log trimmed |
| `f1a61be` | feat(app): Add folder in the web form's order and wording, with Advanced |
| (last) | docs: AGENTS.md, README, RELEASE_NOTES, phone screenshot test, this report |

## What changed

- **Theme.**
  - New style classes:
    - `Border.dialog`: the card plus the `Shadow` token, now a `BoxShadows` resource.
    - `TextBlock.h3`.
    - Notices: `Border.notice` is the warning style, with `.error` (renamed from `.danger`) and `.info`.
    - `Border.banner(.error)` and `StackPanel.footer`.
    - `RadioButton.tab` and `RadioButton.type` for the web form's tabs and type cards.
  - Every `TextBlock` now wraps through the theme, so the 103 inline `TextWrapping="Wrap"` attributes are gone.
  - Five copied shadows became `Classes="dialog"`.
  - Fluent's text-box keys are `StaticResource` aliases of the tokens inside each theme dictionary. Before, they were copied colour literals in App.axaml. New tokens: `InputBg`, `BorderHover`, `Placeholder`.
  - The `{DynamicResource Border}` bug in SelectionView is fixed: it was an unknown key, so that border had no brush.
  - Tray dots use the palette's Success and Danger colours.
- **Labels** come from the web through `Format` (`Services/Text.cs`):
  - modes ("Two-way sync", "Mirror", "Backup");
  - type pills with encryption ("Backup · 🔒 End-to-end");
  - storage types;
  - all seven alert kinds and their tones;
  - state pills worded like `StatusPill` ("Not set up yet", "⚠ Verify failed", Paused in warning colours).
- **Folder card.**
  - The head shows the name, the type pill and one state pill.
  - Then the place (path, a Mirror's direction, or a phone backup's counts) and one status line (last run · result · next run).
  - The main actions stay on the card: Sync/Back up now, Open folder, Photos…/Contacts…, or the one that unblocks the folder (Unlock…, Set up encryption…, Choose folder…).
  - The rest goes behind ⋯ (`FolderViewModel.MoreActions`): Pause/Resume, Change folder…, Ignored here…, Restore…, Conditions…, Stop syncing here….
  - Choose folder… and Change folder… are one command.
  - Below 560 px the actions move under the title (`ContainerQuery`).
- **Dialogs.** Stop syncing here, Conditions, Restore and Sign out were inline panels. Each is now a dialog in one style: title, text, then Cancel and the primary button at the bottom right.
  - They all share one `PanelDialog` overlay and one `PanelDialogView`.
  - The view-model flags and commands are unchanged, so tests and the phone automation still work.
- **Icons.** One set (Material Design Icons, filled, 16 px `PathIcon`), used in the top bar, ⋯, dismiss, the ignore tree and the folder picker.
- **Settings.**
  - Updates moved into This app (desktop only).
  - The sign-out question is a dialog.
  - About has one GitHub link.
  - The agent line no longer shows the pid.
- **Log.** One level drop-down (Debug / Info / Warning / Error); Pause and Follow live lost their ▶/⏸.
- **Add folder** follows the web form:
  - title "Add folder", with tabs New folder / Existing folder;
  - type cards with the web's labels and blurbs;
  - then Name, Storage, Directory on the storage, Sync every;
  - an Encryption drop-down with the web's three choices and hints, replacing the two checkboxes;
  - the folder on this device;
  - Advanced: Wait after changes, preset, ignore, where photos go;
  - Cancel and Add folder at the bottom right.
- **Bug fix (own commit).** In smoke-desktop's "a failing folder notifies", a `chmod 000` root synced as up to date because an incremental run with no recorded changes never touched the root.
  - `FolderSyncer.PrepareAsync` now lists the root first (`ListOrRefuse("")`).
  - `IncrementalScanTests.AnUnreadableRoot_WithNoRecordedChanges_RefusesTheRun` fails without the fix.
- **Automation.** The desktop's `folder <name> | <label>` falls back to the ⋯ entries, so smoke's Pause/Resume/Change folder… still work. The phones' add-folder automation takes `encryption=None|Transport|EndToEnd`; `e2e=true` still works. smoke-ios scrolls to the conditions line by its new name.

## Removed

- Settings: the "Open the web UI" button (the top bar and the tray have it), the Updates card (folded into This app), the inline sign-out panel, the agent's pid, and the "Self-hosted…" credits line.
- The version pill is no longer a link; the GitHub link is in About only.
- The dashboard: *New folder…* and *Add to a folder…* are merged into *Add folder…*; the empty state's "Open the web UI" button and the separate 🔒 pill are gone.
- Folder cards: the inline Restore, Conditions and Leave panels, and the visible Pause/Change folder…/Ignored here…/Conditions…/Stop syncing here… buttons (now in ⋯).
- Log: the four level toggles (`LogFilterLevel`, `SetLevel`, `IsEverything`/`IsInfo`/`IsWarnings`/`IsErrors`).
- Add folder: the two encryption checkboxes (`Encrypted`, `EndToEnd`), `ModeHint`, `JoinTabText`, `SubmitText`, and the per-tab titles.
- Code: `FolderViewModel.IsEndToEnd`, `SettingsViewModel.OffersWebUi` and `OpenWebUi`, `IgnoreNode.Icon`, the `AccentColor` token, `Format.Mode(mode, direction)`, and Fluent's literal ThemeDictionaries in App.axaml.
- 5 copied `BoxShadow`s, 103 `TextWrapping="Wrap"`, and the ☰ ⚙ ✕ 📁 📄 ↪ ▶ ⏸ glyphs.

## Line counts (cleanup → branch)

DashboardView 198 → 159, SettingsView 146 → 130, LogView 118 → 105, AddFolderView 204 → 211, PanelDialogView new (87),
FolderViewModel 231 → 282 (MoreActions, StatusLine, PlaceText, the panel dialogs), LogViewModel 291 → 284,
Controls.axaml 228 → 303 (dialog, banner, footer, tab, type), Tokens.axaml 67 → 107 (icon glyphs, input tokens, aliases).
App + Desktop overall: 712 insertions, 491 deletions.

## Tests

- `dotnet build ASync.slnx`: 0 warnings, 0 errors.
- App.Tests: 386 passed (383 before C6's new tests).
  - New tests: the ⋯ menu entries per folder kind and its dialogs (`PageViewModelTests`); the real flyout's entries running their commands (`ViewTests`); the level drop-down (`LogTests`); `ScreenshotTests`, which only renders with `ASYNC_APP_SHOTS` set.
  - Updated: Leave, Ignore, Background, Photos, Collections, AddFolder and PhoneOnly.
- ASync.Tests: 702 passed, 153 skipped (the remote back-ends, skipped without the `ASYNC_TEST_*` variables). That includes the new `AnUnreadableRoot_WithNoRecordedChanges_RefusesTheRun`.
- `scripts/check-android.sh` and `scripts/check-ios.sh`: both heads compile with 0 warnings.
- **Runtime:** `XVFB=… SCREENSHOTS=… scripts/smoke-desktop.sh` passed in full: 69 checks, "All desktop checks passed".
  - That includes "a failing folder notifies" (`chmod 000`), which failed before the fix.
  - It also covers the ⋯ menu through the automation (Change folder…, Pause, Resume), the sign-out dialog and the tray.
  - The stack was brought down by the script.
- **Screenshots:** sent to the user and copied over the README's existing ones in `docs/screenshots` (27 desktop, 2 phone log).
  - Desktop shots come from the real app under Xvfb.
  - Phone shots are headless 390 px renders, light and dark: dashboard, Stop syncing and Conditions dialogs, Add folder, Settings, Log.
- **Only compiled, not run:** the Android and iOS heads (no emulator or simulator run in this task).

## Decisions

- The GitHub link stays in About and the version pill is plain text, as recorded in the approved mockups.
- The tray menu is the OS's native menu and can't take the palette; only the tray icons use it.
- The ⋯ menu is built from view-model data (`MoreActions`), so tests, the automation and the phone heads can reach every entry without opening the flyout. A headless test also opens the real flyout.
- The inline panels became dialogs by pushing a `PanelDialog` from the existing flags. That kept every command and test hook.

## Open items

- `BackgroundTests.AFolder_ShowsItsConditions_AndWhatItWaitsFor` failed once ("Wi-Fi" substring) and then passed in every later run. It looks timing-dependent; I didn't investigate.
- The phone screens were rendered headless (Avalonia.Headless, 390 px), not on an emulator or a device. The Android and iOS heads were only compiled (`check-android.sh`, `check-ios.sh`).
