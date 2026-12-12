# Task C2 report: scripts and test tidy

Branch `task/c02-scripts` (from `cleanup` at bff6427). Commits:
- `42d3c7b` test: the manual C# smoke checks become API tests on PostgreSQL
- `c443db9` scripts: smoke helpers shared in scripts/lib/smoke-common.sh
- `00796df` scripts: e2e-sync.cs without unused options, bench-scan.cs removed, server tests in Tests/Server
- `92c40ad` scripts: e2e-sync.cs compiles again (two serverLog locals in one scope after the guards went)
- the fix of smoke-agent-service's last `server_has` call, and this report

## What changed

### The three C# smoke scripts → tests
Every check of `smoke-devices.cs`, `smoke-storage.cs` and `smoke-snapshots.cs`, and where it went:

| Check | Now |
|---|---|
| **smoke-devices.cs** | |
| setup → register/login | ApiWorld (every API test), ApiDeviceAuthTests (`needsSetup` false afterwards) |
| wrong password → 401 | **ApiDeviceAuthTests.APerson_SignsInWithTheRightPasswordOnly** |
| enrollment code; pair URI has `async://pair?s=` | **ApiDeviceAuthTests.AnEnrollmentCode_…** |
| enroll with the code typed lower case | **ApiDeviceAuthTests.AnEnrollmentCode_…** |
| one-time code used twice → 400 | **ApiDeviceAuthTests.AnEnrollmentCode_…** (also DeviceProvisioningTests) |
| device signs a challenge, reads /self | **ApiDeviceAuthTests.AnEnrollmentCode_…** |
| device token cannot manage devices → 403 | duplicate: ApiSecurityTests.ADeviceToken_Gets403_OnEveryPeoplesEndpoint |
| another key cannot sign in as the device | **ApiDeviceAuthTests.AnEnrollmentCode_…** (also DeviceProvisioningTests) |
| device-code flow: start, poll Pending, approval page sees it, approve, poll Approved, sign in | **ApiDeviceAuthTests.ADeviceCode_ApprovedByItsPerson_…** |
| revoke → 204; old token 401; cannot sign in; other devices keep working | **ApiDeviceAuthTests.ARevokedDevice_…** |
| `/health` 200 | **ApiDeviceAuthTests.APerson_SignsIn…** |
| SPA served for client-side routes | **e2e-sync.cs** ("the web UI is served for its own routes"; the test server has no built wwwroot) |
| **smoke-storage.cs** | |
| admin may create Local, roots listed | **ApiStorageBackendTests** (and bob may not) |
| test unsaved Local settings | **ApiStorageBackendTests** |
| Local outside the roots refused | duplicate: StorageBackendServiceTests.LocalPaths_MustStayInsideTheAllowedRoots |
| create, saved test passes, list shows it as working | **ApiStorageBackendTests** |
| S3 secret not returned, `secretsSet` lists it | duplicate: StorageBackendServiceTests.Secrets_AreNeverReturned_… |
| S3 missing bucket explained | **S3BackendTests.ConnectionTest_NamesAMissingBucket** (StorageBackendFactory.TestAsync, needs ASYNC_TEST_S3) |
| S3 update without re-typing the secret keeps it | duplicate: StorageBackendServiceTests (…KeptWhenAnUpdateLeavesThemEmpty, WithSecretsFrom_KeepsOnlyMissingSecrets) |
| user cannot create Local | duplicate: StorageBackendServiceTests.Users_CannotCreateLocalOrSharedBackends |
| user sees no one else's back-ends | duplicate: ApiSecurityTests.Lists_ShowOnlyTheCallersOwnThings |
| user cannot test with someone else's secrets | duplicate: ApiSecurityTests.Ids_InRequestBodies_AreCheckedToo |
| user cannot delete it → 404 | duplicate: ApiSecurityTests.APerson_Gets404_ForEverythingOfAnotherPersonById |
| delete → 204 | **ApiStorageBackendTests** |
| **smoke-snapshots.cs** | |
| device enrolls, attached, backs up through the gateway (real client) | **ApiSnapshotTests** |
| list: one snapshot, with the device's name | **ApiSnapshotTests** |
| root tree, directories first | **ApiSnapshotTests**; also SnapshotServiceTests.ListsDirectories_DirectoriesFirst_… |
| docs/ listing | duplicate: SnapshotServiceTests.ListsDirectories_… |
| file through a link, byte-identical, attachment + filename* | **ApiSnapshotTests** |
| non-ASCII file name kept | **ApiSnapshotTests** |
| directory as ZIP | **ApiSnapshotTests**; also SnapshotServiceTests.ZipsDirectories_… |
| whole snapshot as ZIP keeps the empty directory | duplicate: SnapshotServiceTests.ZipsDirectories_WithFilesAndEmptyDirectories |
| link works without a token; tampered link 403 | **ApiSnapshotTests**; also SnapshotServiceTests.DownloadTickets_RoundTrip_AndRejectTampering |
| missing path 404, `..` 400, unknown snapshot 404 | duplicate: SnapshotServiceTests.MissingPaths_Files_AndEscapes_AreRejected |
| ZIP of a file → 400 | **ApiSnapshotTests** |
| end-to-end folder → 409 naming `async-cli restore`; two-way → 400 | duplicate: SnapshotServiceTests.OnlyTransportBackupFolders_CanBeBrowsed (two-way also in e2e-sync.cs) |
| another user 404 on list and link | duplicate: ApiSecurityTests.APerson_Gets404_… |
| device token cannot browse → 403 | duplicate: ApiSecurityTests.ADeviceToken_Gets403_… |
| folder shows the device's last sync | **ApiSnapshotTests** |

### Shared shell helpers
`scripts/lib/smoke-common.sh` (45 lines): `pass`, `fail`, `note`, `check`, `section`, `need`, `wait_for`, `api` (re-login every
10 minutes when `$relogin` is set), `server_has FOLDER NAME`, and the app-state helpers `state`/`has`/`wait_state`/`folder_json`
over the script's own `ctl`. Sourced (after `cd` to the repo root) by smoke-agent-service, smoke-desktop, smoke-update,
smoke-android and smoke-ios; the iOS parts lost their own `note`. Each script keeps its own `ctl`, `shot`, `compose` and
`cleanup` (they differ). Bash 3.2 / BSD-safe (no new constructs). Behaviour differences:
- `wait_for` polls every 0.5 s everywhere; smoke-desktop and smoke-update polled every 0.25 s (same time limits).
- smoke-agent-service's `server_has NAME` became `server_has "$folder" NAME`.
- smoke-android/ios set `relogin` to the admin login body they register with; the others never re-login (as before).
- `smoke-packages.sh` keeps its own helpers: it runs inside Debian/Fedora containers and its `fail` has no detail.
- `ios.yml` path filters (pull_request paths and the main-push `relevant` regex) include `scripts/lib/*.sh`, so a change to
  the helpers still runs the iOS job. That's the only workflow change.

### Other scripts
- `bench-scan.cs` removed: a one-off benchmark from task 26, only cited in old test records.
- `e2e-sync.cs`: `--server-container` is required (e2e-sync.sh always passes it), which removed 15 `if (serverContainer is
  not null)` guards; `--admin`, `--password` and `--webhook-host` were never passed and are gone (constants / host.docker.internal).
  Header rewritten.
- `e2e-sync.sh` kept: it builds the CLI and the image, sets the server's fast-poll env vars, starts and removes the Compose
  stack and handles KEEP / NO_DOCKER_AGENT / ASYNC_E2E_PREBUILT (CI). Moving that into C# would be longer, not shorter.
- `smoke-agent-service.sh`, `smoke-packages.sh`, `smoke-update.sh`, `web-shot.mjs`: no options or branches for removed
  features (every web-shot option is used by smoke-ios-collections.sh; KEEP and the version vars are live).

### Tests
- The 19 server unit-test files at the root of `src/ASync.Tests` moved to `Server/` (namespace `ASync.Tests.Server`);
  `Fakes.cs` and `GlobalUsings.cs` stay at the root. No test logic changed.
- No tests for removed code paths were left (C1 got them).

### Docs
- CLAUDE.md "Running": the three `dotnet run scripts/smoke-*.cs` lines replaced with `scripts/e2e-sync.sh` and
  `scripts/smoke-agent-service.sh`.
- AGENTS.md: the scripts list drops the three C# smoke scripts and adds lib/smoke-common.sh, package.sh, smoke-packages.sh,
  smoke-update.sh, render-icons.cs and web-shot.mjs; the snapshot-browsing "Checks" paragraph names ApiSnapshotTests.
- README's developer section named none of the removed scripts: unchanged.
- RELEASE_NOTES.md: **no bullet** (nothing changes for users); the v0.1.10 heading already carries 2026-12-07.

## Removed
- `scripts/smoke-devices.cs` (134), `scripts/smoke-storage.cs` (120), `scripts/smoke-snapshots.cs` (196), `scripts/bench-scan.cs` (207)
- ~110 lines of copied helpers in five smoke scripts and three iOS parts
- e2e-sync.cs: 3 unused options, 15 guards

## Line counts
- `scripts/`: 6335 → 5580 lines (25 → 21 files, the new lib included).
- `src/ASync.Tests`: +255 lines (three API test files 242 lines, the S3 test 13).

## Test results
- `dotnet build ASync.slnx`: 0 warnings, 0 errors.
- `dotnet test src/ASync.Tests` with the async-test containers: **743 passed, 0 skipped, 0 failed** (C1: 736; +7 new).
  Without them: 642 passed, 101 skipped.
- `dotnet test src/ASync.App.Tests`: 377 passed.
- The async-test containers were brought down (`down -v`).

## Runtime check
- `scripts/e2e-sync.sh` with `NO_DOCKER_AGENT=1` (two local agents; the in-container agent skipped to save RAM): **319 checks
  passed**, including the new "the web UI is served for its own routes". Its first run failed to compile: removing the
  guards had put two `serverLog` locals in one scope (fixed in 92c40ad).
- `scripts/smoke-agent-service.sh`: **all 35 checks passed** on the second run. The first run found one `server_has` call I had
  left with one argument. Under `set -u` it ended a pipeline subshell, which ran the cleanup trap mid-test (unit
  uninstalled, work dir removed). Fixed.
- I ran the e2e stack instead of `docker compose up -d --build` on :5100 because the machine has only 2.5 GB of RAM:
  e2e-sync.sh builds and runs the same server image and PostgreSQL itself.
- `bash -n` on every shell script touched (all of `scripts/*.sh` and `scripts/lib/smoke-common.sh`): clean. shellcheck is
  not installed here.
- Not run: smoke-desktop.sh, smoke-update.sh (Xvfb), smoke-android.sh (emulator), smoke-ios*.sh (macOS). Their changes are
  the same helper swap as in smoke-agent-service.sh, which ran.
- Cleanup: both stacks removed by their scripts, the two server images built here (`async-e2e-async-server`,
  `async-agent-smoke-async-server`) removed, the build cache pruned, `artifacts/` deleted, `dotnet build-server shutdown`.
  `async-cli:e2e` (4 days old, not built here) left alone.

## Open
- The iOS scripts' changes are only `bash -n`-checked here; C7's iOS CI run exercises them (and the lib) on macOS.
- smoke-android.sh was not run (no emulator here); its change is the same mechanical one, `bash -n` clean.
