# Task D2 report: open layout, part 2

Branch `task/d02-open-layout-2` (from `cleanup`), pushed. All seven steps of the brief are done; nothing is left for D3
from the brief (see "Left over" for small follow-ups).

Commits:
- `9db5815` feat: Photos, Contacts and Calendars folders in the open layout (templates, `.async/media` sidecars,
  restorers through `OpenFileAsync`, template field in the web form and the app)
- `2738add` feat(engine): resumable conversions to the open layout and between encrypted and plain (`OpenLayoutConverter`)
- `5936140` feat: conversion jobs on the server (`ConversionService`, `ConversionWorker`, migration `FolderConversion`),
  `async-cli convert`, *Convert…* in the web UI
- `726ac4a` feat: adoption by the gateway's hash (`GET storage/hash`, `IContentHashing`), Mirror Upload adoption rule
- `a214d2c` feat: end-to-end encryption for Mirror and two-way folders (server rule, web form, app, Convert…)
- `35507df` fix(engine): `PreserveAsync` keeps a version by file id when modification times were lost
- `c39c111` test(e2e): the two stale checks (`addedFromDevice`, `quota.quotaBytes`); the Android/iOS smoke scripts too
- `4d46806` docs (AGENTS.md, README, design doc, RELEASE_NOTES) and step 7: unreachable repository creation removed;
  conversion adopts an earlier Mirror/TwoWay tree without `layout.json`
- `4ee7bf3` fix(storage): WebDAV listings decode names with escapes on Linux (found by the runtime check)
- this report

## Removed
- `BackupRepositoryService.CreateOrAdoptAsync`: the `Repo.InitAsync` branch for repository-layout folders (a folder has
  that layout only when a repository already exists, which takes the take-over branch).
- `RepositoryAccess.InitializeEndToEndAsync`: its `Repo.InitAsync` branch (an existing repository is refused first).
- `BackupRepositoryService.SetUpAsync`: the unencrypted-repository branch (never reached since D1).
- The rule "end-to-end only for Backup" (server, web `backupOnly`, app `CanEncrypt`/`OnModeChanged`).
- `addedFromDevice` reads in `e2e-sync.cs`, `smoke-android.sh`, `smoke-ios.sh`.
- The web "Converted" pill idea (impure render); the card shows a pill only while a conversion runs.

Nothing in the repository layout was deleted: AGENTS.md "Old formats" lists what stays, for existing Backup folders and
their conversion only.

## Size
`git diff --shortstat cleanup..HEAD`: 64 files, +3539 / −258 (before this report). Production code (C#, TS, AXAML,
without migrations and tests): 44 files, +1331 / −196. Tests: 11 files, +804 / −15.

## Tests
- `ASync.Tests` without containers: 701 passed, 153 skipped. With the async-test containers (PostgreSQL API tests, S3,
  WebDAV, SFTP, SMB): **854 passed, 0 skipped** (run before the WebDAV fix; the WebDAV classes, 26 tests, ran again after it).
- `ASync.App.Tests`: 377 passed. `scripts/check-ios.sh`: OK. Web: `tsc` and `eslint` clean.
- `scripts/e2e-sync.sh` (`NO_DOCKER_AGENT=1`): **all checks passed**, the two stale ones included.
- New tests: `OpenMediaTests` (templates, clashes, adoption, restore with sidecars, contacts), `OpenConversionTests`
  (every snapshot restorable after repository → open, older snapshot as the tree, crash at every step and resume for
  both converters, plain → encrypted → plain), `ConversionServiceTests` (Transport → None → Transport with a new
  recovery key, repository → None, device-run jobs, an earlier TwoWay tree without `layout.json`, refusals),
  `UploadTests` (Mirror Upload adoption by the gateway's hash with no reads or uploads of equal files; the hash call is
  member-only), `EndToEndSyncTests` (TwoWay and Mirror: set-up, refusal before unlock, unlock by recovery key, no
  plaintext names or contents on the storage), `OpenLayoutTests` (preserve by file id after a copy that lost times),
  conformance: recursive listing of names with spaces and `%` (fails on WebDAV without the fix).

## Runtime-verified (Docker, project `async-d2`, port 5196) versus only compiled
Verified:
- **Old repository Backup folder converted:** a repository made the pre-open-layout way (two snapshots) was taken over
  with its recovery key (layout `Repository`), converted to the open layout keeping the server's key (encrypted names
  on the disk), then to *None*: plain `docs/plan.txt` and `photo.bin` on the disk, one Open key file, and both snapshots
  read `docs/plan.txt` back ("first plan" / "second plan, changed") through the server's snapshot API.
- **Encrypted folder made plain:** the same folder, Transport → None, as above.
- **WebDAV tree adopted:** a five-file tree put on WebDAV (bytemark container, times = upload time), a Mirror Upload
  folder on it, a device with the same files (older times), one same-size edited file and one new file. The gateway
  log shows 5 `GET storage/hash`, 2 `PUT file` (the edited and the new file), no `GET file`; `async-cli sync` said
  "2 up, 0 down, 0 deleted", then "0 up". The first attempt found the WebDAV bug below.
- Screenshots sent to the user (SendUserFile): Convert… on the old repository, "Where photos go" in Add folder, and
  Convert… on the now plain folder with the kept-keys warning.

Only compiled/unit-tested: the progress pill while a long job runs (jobs here finished within 2 s), `async-cli convert`
for end-to-end folders (unit-level through `ConversionService.ReportAsync`, not run against a stack), the app's
template field and end-to-end checkbox in other modes (App.Tests), Photos placement on a real phone.

Stack, WebDAV and async-test containers are down (`down -v`), the server image removed, images and build cache pruned,
`dotnet build-server shutdown` run.

## Decisions (mine, in the design doc's "As built" notes)
- Contacts and calendars keep their current tree (directory per account/calendar + `account.json`); no template.
- Photo sidecars live in `.async/media/<path>.json` and are snapshotted with the tree; template changes apply to new
  photos only.
- Repository → open moves the repository (no replay). The "new history store" offer for None → encrypted is not
  built; the dialog warns instead. Server key ↔ end-to-end is refused (go through None).
- Devices pause through `DeviceFolderDto.Paused` while a job runs (instead of a 409 per run); the server skips the
  folder's prune and check.
- Going to the server's key makes the server and recovery key files when the job starts, so the recovery key is shown
  in the start response.
- The WebDAV fix (not in the brief) is in, since adopting Nextcloud trees depends on it.

## Left over (small)
- The new history store option for None → encrypted (design section 9), if wanted.
- A device-side conversion run against a real stack (`async-cli convert` on an end-to-end folder) and an e2e section
  for conversions.
- Progress of a long server job is saved every 2 s; nothing shows the step names in the apps (web only).
