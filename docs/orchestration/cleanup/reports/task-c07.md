# Task C7 report: end-to-end check and docs

Branch `task/c07-final` (from `cleanup` at 48f75de), pushed. The series' summary is in `../final-report.md`.

## Commits
- `0cf5e34` test(app): `AFolder_ShowsItsConditions` waits for the property `Update` writes last
- `a4e073c` refactor(server): drop `Folder.CreatedByDeviceId/Name` (migration `DropFolderCreatedByDevice`)
- `65c6ff2` fix(gateway): devices can remove empty directories on the storage
- `412d545`, then a follow-up: fix(restore): after a conversion, the default snapshot is the newest of the device or the folder
- `fbc983c` docs: final pass; v0.1.10 notes as one summary
- test(ios), test(android) ×2: the phone smoke scripts on the open layout and download links
- this report and `final-report.md`

## Open items closed
- **Flaky `BackgroundTests.AFolder_ShowsItsConditions_AndWhatItWaitsFor`:** the fake agent's event is applied on its own
  thread; `FolderViewModel.Update` sets `ConditionsText` before `RefreshTimes` sets `NextRunText`, so the test could see
  the first without the second. It now waits for `NextRunText` (written last). 15 runs in a row passed.
- **`Folder.CreatedByDeviceName`:** removed (the simpler choice: C4 had removed the "added from" note on purpose), with
  `CreatedByDeviceId`, which only reclaim updated and nothing read.
- **No encryption → encrypted with a new history store:** not small, left for the user (final report).

## Found by the runtime checks and fixed
1. **A device-run conversion left the repository's empty `data/`, `index/`, `keys/`, `snapshots/`, `locks/` at the folder
   root.** `RemoteStorageBackend` had no `DeleteDirectoryIfEmptyAsync` (the interface default does nothing). New gateway
   route `DELETE api/sync/folders/{id}/storage/directory`; test `UploadTests.EmptyDirectories_AreRemovedThroughTheGateway…`.
   Verified live: the later E2E → None conversion removed its encrypted directories.
2. **After a conversion, `restore` without `--snapshot` took the newest *converted* snapshot**, skipping every run since:
   open-layout snapshots have the source `"folder"`, converted ones their device's id. `Repository.DefaultSnapshot` is the
   one rule now (CLI and the apps' photo/collection restores); test `SnapshotIdTests.ARestore_TakesTheNewest…`.
3. **The phone smoke scripts still expected the repository layout** (photo names `name~id`, sidecars beside them) and the
   Android ones used the bearer-token `file`/`merged` routes removed in C1. iOS photos and Android photos/collections
   updated (the iOS CI run checks the iOS part).

## Docs
AGENTS.md (end-to-end in every mode, removed fields, CLI `convert`, scripts list, server layout, web structure, the
restore rule and gateway route, a cleanup milestone), README (encryption wording, settings table now complete:
`Alerts__KeepResolvedDays`; `MaxSinglePutMB` wording; check-android), CLAUDE.md (architecture table had 7 projects
missing), docker-compose.yml comment, RELEASE_NOTES v0.1.10 rewritten as New / Changed / Removed / Fixed, dated 2026-12-09.

## Removed
`Folder.CreatedByDeviceId`, `Folder.CreatedByDeviceName` and reclaim's re-crediting of it.

## Tests and checks
See `../final-report.md` "Checks run in C7". ASync.Tests 704 passed / 153 skipped (no containers), App.Tests 386, build
0 warnings. Runtime: upgrade from main in place, conversions, web screenshots, e2e-sync (340), smoke-agent-service (35),
smoke-desktop (all), check-ios, one iOS CI run. Not run: smoke-packages, smoke-update (no nfpm), Android emulator (no
workload). Cleanup: stacks down with `-v`, server images and dangling layers pruned, `artifacts/` removed,
`dotnet build-server shutdown`. The async-test containers were not used.
