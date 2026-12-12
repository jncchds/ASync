# Task C1 report: server cleanup

Branch `task/c01-server` (from `cleanup` at 2e14139), worktree `.claude/worktrees/task-c01`. Commits:

| Commit | What |
|---|---|
| f0bd812 | Remove unused routes, older-client branches, dead members and planning comments |
| 62cbf6c | One service and one controller for the lists devices report (albums, contacts, calendars) |
| 3e53586 | Shared download plumbing for snapshots and plain files |
| a2c9804 | `ServiceResult` with an error kind, one `ToActionResult`, one owner lookup |
| c49706e | One `ScheduledService` base for the periodic hosted services |
| 849715a | Split `FolderService` by job |
| 2bb8146 | Program.cs as `Add*` groups, options in `Options/`, primary-constructor controllers |
| 5514320 | Test fix: the contacts-list API test expects the Unsupported reason |
| c82f831 | Docs: AGENTS.md server code layout, removed routes, renamed services; release note |
| (this) | This report |

## Changes

- **Routes:** see "Removed". `smoke-snapshots.cs` now downloads through `download-link`. `e2e-sync.cs` `WaitForPurge`
  polls `GET /api/purges`. `DELETE /api/folders/{id}?purge=true` answers 202 with the job (the web UI already accepted it).
- **Lists devices report:** `DeviceListService` + `DeviceListsController` (same routes `PUT api/sync/media/albums`,
  `PUT api/sync/collections`) replace DeviceMediaService/DeviceCollectionsService and MediaController/CollectionsController.
  One private generic `AskAsync` covers the wake/ask/fallback flow for both.
- **Downloads:** `DownloadTickets<T>` (open generic singleton) and an abstract `FolderFilesController` (owner check,
  link, streaming, safe file name) shared by `SnapshotsController` and `PlainFilesController`; the services no longer
  touch Data Protection.
- **Errors:** `ServiceResult<T>` carries `ErrorKind` (BadRequest, NotFound, Conflict, Forbidden); `ToActionResult(ok?)`
  and `ServiceResult.NotFound("folder")` → 404 `{ message: "No such folder." }`. `IUserOwned` (Folder, Device,
  EnrollmentToken, AlertChannel) + `User.Owned(entity)` replace the hand-written owner checks.
- **Schedulers:** `HostedServices/ScheduledService` (first delay, period, fresh scope per pass, failure logged, Enabled/Off).
  AlertScheduler, MaintenanceScheduler, StorageHealthScheduler, `CleanupScheduler` (was CleanupService) and
  `FolderBackendSweeper` (moved to HostedServices/) derive from it.
- **Folders:** `FolderService` (678 → 259 lines: create, edit, list, delete), `FolderMembershipService`,
  `BackupRepositoryService` (repository create/adopt, server key, recovery keys), `FolderMaintenanceService` gained the
  maintenance claim/report code, static `FolderMapper`.
- **Program.cs** (273 → 62 lines): `ServiceRegistration.cs` (`AddDatabase`, `AddCore`, `AddUsageAndHealth`, `AddPurges`,
  `AddPushAndAlerts`, `AddRealtime`, `AddApi`), `Auth/AuthRegistration.AddAsyncAuth` (JWT events as named methods, OIDC),
  `RateLimits.AddRateLimits` with one `PerMinute` helper for the three fixed-window policies. CLAUDE.md note updated.
- **Options/**: AlertOptions, SmtpOptions, UsageOptions, HealthOptions, UploadLimits (moved), MaintenanceOptions and
  JwtOptions (new; replace the raw `IConfiguration` reads). `appsettings.Local.example.json` now lists every key the
  server reads (Jwt, Oidc, Storage:LocalRoots, Uploads, Usage, Quotas, Health, Maintenance, Alerts, Smtp, Push incl.
  Apns) with defaults; README's settings table gained the missing keys (Jwt lifetimes, Oidc:RequireHttpsMetadata,
  Usage:FirstScanSeconds, Health:TimeoutSeconds) and points at the example file.
- **Controllers:** all now use primary constructors (FolderStorageController, Auth, Users, DeviceAuth, Devices, Alerts,
  Push, Usage, StorageBackends in this task; Sync, Folders, Snapshots, PlainFiles earlier).

## Removed

- `GET /api/folders/{id}/snapshots/{sid}/file`, `…/zip`, `…/merged` (bearer-token downloads; links do all three).
- `GET /api/folders/{id}/files/download` (bearer-token plain download).
- `GET /api/purges/{id}`.
- "Older ASync" branches: nullable `DeviceBrowseState` media/contacts/calendars (now `MediaAccess.Unsupported` by
  default), `BrowseAvailability.Unsupported`, the "runs an older ASync" messages, the legacy `IsRemovable` guess.
- The throwing default `IDeviceBrowseChannel.CollectionsAsync`.
- Dead members: `Repository.BlobCount`, the `DeviceProvisioningService.ToDto` overload, S3Backend's test-only
  EnsureBucketAsync/GetMetadataAsync (moved into RemoteBackendTests), AccountDeletionService's NotFound const, the old
  ServiceResult in DeviceProvisioningService.cs.
- DeviceMediaService, DeviceCollectionsService, MediaController, CollectionsController, CleanupService (renamed),
  FolderBackendSweeper's old home in FolderBackendCache.cs.
- "task NN" / M1 / M2 / "for now" comments in server code.

## Line counts (C#, excluding migrations; `git grep -c ''` on `cleanup` vs the branch)

| Project | Before | After |
|---|---|---|
| ASync.Api | 7792 | 7654 |
| ASync.Contracts | 1408 | 1405 |
| ASync.Core | 1210 | 1217 |
| ASync.Engine | 2993 | 2991 |
| ASync.Storage | 1316 | 1302 |
| ASync.Tests | 14299 | 14420 (new ServiceResultTests, ScheduledServiceTests, more cases) |

Program.cs 273 → 62, FolderService.cs 678 → 259.

## Tests

- `dotnet test src/ASync.Tests`: 642 passed, 94 skipped without containers; **736 passed, 0 skipped, 0 failed** with
  the async-test containers (PostgreSQL, SeaweedFS S3, WebDAV, SFTP, Samba). The containers were brought down (`down -v`).
- `dotnet test src/ASync.App.Tests`: 377 passed.
- New: `ServiceResultTests` (each ErrorKind's status and body, the ok projection), `ScheduledServiceTests` (runs again
  after a failure, disabled never runs, stopping ends the loop), `DeviceBrowseServiceTests.AConnectionThatReportedNothingYet_IsOffline`.
- `dotnet build ASync.slnx`: 0 warnings, 0 errors.

## Runtime check

- `docker compose -p async-c01 up -d --build`: server and PostgreSQL healthy; RAM stayed within the machine's 2.5 GB.
- `smoke-devices.cs`: all checks passed.
- `smoke-snapshots.cs` (now through download links): all checks passed, including a 3 MB file identical, a directory and
  a whole snapshot as ZIP, a link without a token, a tampered link refused.
- With an admin token: `GET /api/folders`, `devices`, `storage-backends`, `alerts`, `alerts/channels`, `purges`,
  `usage`, `users`, `me/alert-settings` all 200; SPA routes `/`, `/folders`, `/devices`, `/storage`, `/alerts` 200.
  Server log: only the expected fresh-database messages.
- `scripts/e2e-sync.sh` with `NO_DOCKER_AGENT=1` (two local agents; the in-container agent skipped to save RAM):
  all end-to-end checks passed, its throw-away stack removed.
- The stack was brought down with `down -v`, `dotnet build-server shutdown` run, and the two server images built here
  (`async-c01-async-server`, `async-e2e-async-server`) removed; `async-cli:e2e` (3 days old, not built here) left alone.

## Decisions

- **Signals not unified:** `PurgeSignal` is a bare wake-up, `UsageScanSignal` carries per-user state (which users to
  rescan); one type would have to grow the union of both.
- **Controller DTO mappers left in place** (AuthController.ToDto, UsersController.ToDto, FolderStorageController.Dto,
  DevicesController.Dto): one-liners used only in their own controller.
- **Stream helpers:** `ZipStreaming` and `SyncWriteBuffer` already share `Services/ZipStreaming.cs`. The Engine's
  `BoundedStream`, `ConcatStream`/`RangeReadStream` (with part uploads) and S3's internal `OwningStream` sit next to
  their only users, so they were not moved. `LocalBackend` stays in the Engine.
- 404s for someone else's entity now carry a `{ message }` body ("No such folder.") instead of an empty NotFound;
  "Device not found." became "No such device.".

## Open items

- C3 (web UI): `api.ts` still has an `'Unsupported'` BrowseAvailability label that the server no longer sends.
- The web UI never called the removed routes; nothing else changed there.
