# ASync — design

The authoritative design document. Keep it current: update it with every architectural or schema change.
`README.md` is the user-facing documentation; `CLAUDE.md` holds the working rules.

## TL;DR

ASync is a self-hosted, multi-user client–server system that syncs and backs up folders, plus photos, contacts
and calendars, across **Windows x64/ARM64, Linux x64/ARM64, macOS ARM64, iOS and Android**. A server (ASP.NET
Core 10 + React UI, in Docker) owns accounts, devices, configuration and per-user storage back-ends. Clients are
Avalonia apps on every platform, plus a headless CLI agent (in Docker). Other people self-host servers using the
published apps, so mobile push goes through a relay that we host.

## Decisions

| Topic | Decision |
|---|---|
| Sync mode | Per folder: `Backup` (snapshots + retention), `Mirror` (one-way) or `TwoWay` (conflict copies) |
| Encryption | Per folder: `None` (readable files on the storage — the default), `Transport` (encrypted on the storage with a key the server holds; the server can read) or `EndToEnd` (device-side; server sees ciphertext), in every mode; changed later with *Convert…* |
| Storage layout | The open layout (`docs/design/open-layout.md`) for every new folder: an ordinary tree on its storage, history in `.async/`. The repository layout of Backup folders made before it is kept for those folders and for their conversion only |
| Storage back-ends (v1) | Local disk/volume, S3-compatible, WebDAV/Nextcloud, SFTP, SMB. Pluggable: Google Drive & co. later |
| Topology | Hub and spoke: everything goes through the server. No peer-to-peer |
| Accounts | Local accounts (password) + optional OIDC single sign-on |
| Device identity | ECDSA **P-256** key pair per device (not Ed25519: .NET has no built-in Ed25519, and the iOS Secure Enclave only supports P-256) |
| Clients | Avalonia everywhere (desktop + mobile), platform services behind interfaces |
| Extra data (v1) | Photos & videos, contacts, calendars. Not SMS/iMessage: iOS has no API, Google Play restricts SMS |
| Distribution | Third parties self-host → a minimal stateless push relay that we host (free Cloudflare Worker) holds the APNs/FCM keys; self-hosters can also push directly or run their own relay (see "Push") |
| Database | PostgreSQL 16 (EF Core + Npgsql) |
| License | MIT (`LICENSE`) |
| App identifiers | `ua.pp.chds.async`: the Android application id and the iOS bundle id |
| Packages | Central versions in `Directory.Packages.props` with transitive pinning |
| Engine crypto | BCL only, so it runs unchanged on iOS/Android: AES-256-GCM with per-object HKDF subkeys, HMAC-SHA256 blob ids, PBKDF2-SHA256 (600k) for passphrases. Not BLAKE3/XChaCha20 (not in the BCL) |
| Repository encryption | Always on. Transport folders' repository key is wrapped by a server-held key (the storage provider sees ciphertext; the server can still browse) and by a recovery key the person holds, so they survive losing the server's database (see "Recovery of Transport folders"); E2E folders' only by the user's passphrase and recovery key |

## Architecture overview

```
 Avalonia apps (Win/macOS/Linux/iOS/Android)      async-cli (Docker)        Browser (React SPA)
              │  REST + SignalR, device JWT            │                         │ REST, user JWT
              └───────────────────────┬────────────────┴─────────────────────────┘
                                      ▼
                     ASP.NET Core 10 server (async-server, Docker)
                     ├─ PostgreSQL 16: accounts, devices, config, index metadata
                     ├─ Storage back-ends per user: local / S3 / WebDAV / SFTP / SMB
                     └─ wake-ups ──► push relay (ours, or direct/own) ──► APNs / FCM; UnifiedPush direct
```

## Solution layout

Projects marked *(later)* do not exist yet.

```
src/
  ASync.Contracts/        DTOs and enums shared by server and clients (no deps). Single source of truth for the API.
  ASync.Core/             Domain models, repository interfaces, pure logic (Security/Codes, Security/DeviceKeys)
  ASync.Engine/           storage interface + LocalBackend, chunking (FastCDC), crypto, repository format, backup/restore,
                          retention/prune/check, plain layout, Local/ (ILocalTree: the device's file tree). BCL-only:
                          shared by the server and every client
  ASync.Storage/          remote back-ends: S3, WebDAV, SFTP, SMB + factory and connection test
  ASync.Infrastructure/   EF Core (AppDbContext, Migrations/), Repositories/
  ASync.Api/              Controllers/, Auth/, Services/, HostedServices/, Options/, Program.cs; wwwroot/ = built SPA
                          (see "Server code layout" below)
  async-ui/               React 19 + Vite 8 + TS: axios api.ts, react-router 7, one index.css
                          (see "Web UI code structure" below)
  ASync.Tests/            xUnit, hand-written fakes
  ASync.Client.Core/      device side: identity/store (Secrets/: file, DPAPI, Keychain), device keys (IDeviceKeyStore,
                          DER → P1363), API client, RemoteStorageBackend,
                          FolderSyncer, BackupJob, SyncAgent, RunProgress
  ASync.Agent.Control/    the agent's local control channel: versioned JSON-lines protocol, endpoint (Unix socket /
                          named pipe), ControlClient, ControlServer. BCL + System.Text.Json source generation only, so the
                          Avalonia app shares it without ASP.NET or the engine
  ASync.Agent/            the agent as a process: AgentRuntime (lock, control handler, SyncAgent), AgentHost (Generic
                          Host: systemd notify, Windows Service, logging), ServiceInstaller (systemd, launchd, Task
                          Scheduler, sc.exe), RollingFileLogger
  ASync.Cli/              async-cli (System.CommandLine): enroll, status, folders, sync, run, set-path, pause/resume, browsing,
                          init-encryption, unlock, convert, snapshots, restore (also offline: --repo), prune, check, forget,
                          service install/uninstall/status/run. References ASync.Storage for offline restores
  ASync.App/              Avalonia 12 shared UI (CommunityToolkit.Mvvm): views, view models, theme (the web UI's tokens),
                          Services/ (IAgentConnector over ASync.Agent.Control or in-process, IAgentServiceManager,
                          IPlatformServices)
  ASync.App.Desktop/      Win/Linux/macOS head (async-desktop): window, tray, single instance, start at login,
                          notifications, installs the agent service; also *is* the service (`async-desktop service run`)
  ASync.App.Tests/        xunit v3: view models with a fake agent, views in Avalonia.Headless
  ASync.App.iOS/          iOS head (task 21): the agent in-process, the Secure Enclave key and the Keychain-sealed store,
                          the app's Documents and bookmarked folders, QR scanner, async://pair links (not in ASync.slnx: needs
                          the ios workload and Xcode; Shared/ is plain C# tested in ASync.App.Tests); BGTaskScheduler,
                          run conditions, reminders, APNs (22); PhotoKit (23); Contacts/EventKit (24); the app group, File
                          Provider domains and NSFileCoordinator reads (25)
  ASync.App.iOS.FileProvider/  iOS File Provider extension (task 25): an NSFileProviderReplicatedExtension over DocumentCatalog,
                          embedded in the app's PlugIns/ (not in ASync.slnx; Shared/ is plain C# tested in ASync.App.Tests)
  ASync.App.Android/      Android head (M4-1): the agent in-process, Android Keystore keys and sealed store, SAF trees,
                          QR scanner, async://pair links, WorkManager and UnifiedPush (M4-2), the documents
                          provider (M4-3) (not in ASync.slnx: needs the android workload). photos (task 19:
                          MediaStore), contacts and calendars (task 20: ContactsContract, CalendarContract)
  ASync.Push/             (later) APNs/FCM/UnifiedPush sender, used by the server (direct mode) and the relay
  ASync.PushRelay/        (later) ASync.Push behind POST /v1/wake, Docker image async-push-relay
relay/cloudflare-worker/  (later) the same relay in TypeScript for free Cloudflare Workers (our hosted relay)
scripts/
  ci.sh                   tests on GitHub instead of this machine: pushes to ci/<task>, waits, prints what failed
  lib/smoke-common.sh     helpers the smoke-*.sh scripts source (pass/fail, wait_for, api, the app's state)
  e2e-sync.sh / .cs       end-to-end sync test: throw-away server stack + real async-cli agents (local and Docker)
  smoke-agent-service.sh  the agent as a real systemd user service: install, sync, restart, uninstall (Linux)
  smoke-desktop.sh        the real desktop app under Xvfb with the real agent service and server stack (Linux)
  package.sh              one target's installers and packages (Velopack, nfpm .deb/.rpm)
  smoke-packages.sh       the .deb/.rpm installed and removed in Debian and Fedora containers
  smoke-update.sh         an AppImage updates itself from build A to build B, agent service included (Xvfb)
  render-icons.cs         packaging/icons from the logo
  web-shot.mjs            a signed-in screenshot of one web UI page (headless Chrome; used by smoke-ios-collections.sh)
  package-android.sh      the Android APK (and AAB): both ABIs, signed (release keystore from CI secrets, else debug)
  smoke-android.sh        the Android app on an emulator: enroll, the system folder picker, SAF sync both ways, backup
                          (its parts: smoke-android-photos.sh, smoke-android-collections.sh)
  check-android.sh        the Android head's C# compiled on Linux against the Android reference assemblies (no app built)
  check-ios.sh            the iOS head's and its File Provider extension's C# compiled on Linux against the iOS reference
                          assemblies (no app built)
  package-ios.sh          the iOS app on a Mac: the unsigned .ipa, a simulator build, or a signed .ipa for TestFlight
  smoke-ios.sh            the iOS app on a simulator (macOS, CI): native server + Homebrew PostgreSQL, enroll, sync, bookmarks
                          (its parts: smoke-ios-background.sh, smoke-ios-photos.sh, smoke-ios-collections.sh, smoke-ios-files.sh)
  test-backends-env.sh    ASYNC_TEST_* variables for the containers of docker-compose.test.yml
```

### Server code layout

- **Program.cs** reads top to bottom: configuration, the `secrets` command, then one `Add*` call per group
  (`ServiceRegistration.cs`: `AddDatabase`, `AddCore`, `AddUsageAndHealth`, `AddPurges`, `AddPushAndAlerts`, `AddRealtime`,
  `AddApi`; `Auth/AuthRegistration.AddAsyncAuth` with the JWT and OIDC events; `RateLimits.AddRateLimits`, one fixed-window
  helper for its three policies), migrations, and the middleware. A new service goes into its group.
- **Options/**: one class per config section, registered as singletons: `AlertOptions`, `SmtpOptions`, `UsageOptions`
  (with `Quotas:WarnPercent`), `HealthOptions`, `UploadLimits`, `MaintenanceOptions`, `JwtOptions`. `DatabaseConnection` adds
  longer timeouts and a minimum pool to the connection string where it sets none. Services take these,
  not `IConfiguration`. `appsettings.Local.example.json` lists every key the server reads, with its default.
- **Services/** hold the logic; controllers stay thin. Folders are split by job: `FolderService` (create, edit, list,
  delete), `FolderMembershipService` (devices joining and leaving, their settings and reports), `BackupRepositoryService`
  (creating or adopting a repository, the server key, recovery keys), `FolderMaintenanceService` (prune and check, by
  the server or claimed by a device), `ConversionService` (conversion jobs, see "Conversions"), `FolderMoveService` (into the
  owner's present directory on shared storage) and the static
  `FolderMapper` (entity → DTO). `DeviceListService` serves the
  lists phones report (albums, contact accounts, calendars) for `DeviceListsController` and the devices' own uploads.
- **ServiceResult<T>** (`Services/ServiceResult.cs`): `Ok(value)` or `Fail(message, ErrorKind)` with `BadRequest`,
  `NotFound`, `Conflict` or `Forbidden`; `ToActionResult(ok?)` turns it into the response (`{ message }` with the
  matching status). Owner checks use `User.Owned(entity)` over `IUserOwned` (folders, devices, enrollment codes, alert
  channels) and answer `ServiceResult.NotFound("folder")`, i.e. 404 "No such folder.".
- **Downloads:** `DownloadTickets<T>` (Data Protection, 5 minutes, purpose `ASync.Download.{T}.v1`) and the abstract
  `FolderFilesController` (owner check, link, streaming with a safe file name) are shared by the snapshot and plain-file
  browsers. Files are only downloaded through links; there are no bearer-token download routes.
- **HostedServices/**: the periodic ones derive from `ScheduledService` (a first delay, then every `Every`, each pass in
  a fresh scope; a failure is logged and the loop goes on; `Enabled`/`Off` for switching it off): `AlertScheduler`,
  `MaintenanceScheduler`, `StorageHealthScheduler`, `CleanupScheduler` (hourly clean-up of expired codes, upload sessions
  and old change-log entries) and `FolderBackendSweeper`. `PurgeWorker`, `UsageScanner`, `PushDispatcher` and `ConversionWorker` (also every minute) wait for
  their signal instead (`PurgeSignal`, `UsageScanSignal`, `PushQueue`: they carry different state, so they stay separate).

## Data model

Implemented (M0):

- **AppUser**: Username (unique), DisplayName, PasswordHash (null = SSO-only), IsAdmin, OidcSubject (unique), CreatedAt.
- **RefreshToken**: browser sessions (hash only, rotated on use) — as in abook.
- **ServerSecret**: generated secrets (JWT signing key) when no env var is set — as in abook.
- **Device**: Id (Guid v7), UserId, Name, Platform, PublicKey (base64 SPKI, P-256), AppVersion, CreatedAt,
  LastSeenAt, RevokedAt.
- **EnrollmentToken**: CodeHash, Label, Reusable, UsedCount, ExpiresAt, RevokedAt.
- **PendingDeviceCode**: DeviceCodeHash, UserCodeHash, Name, Platform, PublicKey, Status, ExpiresAt, DeviceId.
- **DataProtectionKeys**: the ASP.NET Data Protection key ring (OIDC cookies, back-end credentials).

Implemented (M1):

- **StorageBackend**: UserId (null = shared), Name, Type, ProtectedSettings (Data Protection, purpose
  `ASync.StorageBackend.Settings.v1`), CreatedAt, UpdatedAt, LastCheckedAt, LastCheckOk, LastCheckError, and (gap
  item 7) CheckFailures (failed connection tests in a row, periodic or manual; 0 after a success or an edit) and
  UserQuotaBytes (shared back-ends only: the most each user may keep on it; null = no limit of its own).
  UserFolders (shared: `UserId` or `UserName`, how users' directories are named for new folders; rows from before 1.11 are `UserId`).
- **UserArea**: StorageBackendId, UserId (no foreign key), Path (unique per back-end): who has which directory of a shared back-end.

Implemented (M2), both in `src/ASync.Core/Models/Folder.cs`:

- **Folder**: Id, UserId (the owner), Name, Mode (`Backup`/`Mirror`/`TwoWay`), Encryption
  (`None`/`Transport`/`EndToEnd`), Kind (`Files`/`Photos`/`Contacts`/`Calendars`), Layout (`Open`/`Repository`, see
  "Open layout"; the column's default is `Repository`, for rows from before it), PathTemplate (Photos folders: where a
  new photo goes; null = `{yyyy}/{MM}/{name}`), ConversionJson (jsonb, a `FolderConversionDto`: the running or last
  conversion), StorageBackendId, StorageArea (shared back-ends: the owner's directory the folder is in; else empty), RootPath (inside it),
  IntervalMinutes, Excludes (gitignore-style patterns), RetentionJson (a `RetentionDto`), VersionsKeepDays,
  TrashKeepDays, Revision (grows with every change to the folder or its device settings), RepositoryReady
  (false until a device has initialised an end-to-end repository), ProtectedRepositoryKey (Transport folders
  only: the server key, Data Protection purpose `ASync.Folder.RepositoryKey.v1`), RecoveryKeyCreatedAt
  (Transport folders: when the person's current recovery key was made; null = none yet; the key itself
  is never stored), CreatedAt, UpdatedAt.
  - Maintenance schedule (Backup folders): PruneIntervalDays (default 7), CheckIntervalDays (default 30),
    CheckReadDataPercent (default 10). 0 days = off. The defaults are database defaults too, so folders from
    before the migration `FolderMaintenance` have them.
  - Maintenance results: LastPruneAt, LastPruneOk, LastPruneMessage, LastPruneBy and the same four for
    LastCheck. `By` is `server` or a device's name. Writing them does not change `Revision`.
- **FolderDevice**: a device's membership in a folder: Id, FolderId, DeviceId, LocalPath, Direction (Mirror
  only, otherwise null), Paused, LastSyncAt, LastSyncOk, LastSyncMessage (the last run of any outcome), and for
  overdue detection: AttachedAt (attached or last resumed; database default `now()`, so memberships from before
  the migration `AlertsAndOverdue` count from it), LastSuccessAt, ConsecutiveFailures, FailingSince (the first
  failure of the current streak). `FolderService.RecordReportAsync` keeps the last three.

Implemented (gap item 3, alerts), in `src/ASync.Core/Models/Alerts.cs`:

- **AlertIncident**: Id, UserId, FolderId (cascade with the folder), DeviceId (null for folder problems),
  Kind (`Overdue`/`Failing`/`CheckFailed`/`PruneFailed`), FolderName, DeviceName, Detail, OpenedAt, UpdatedAt,
  ResolvedAt (null = open), NotifiedAt (the opening was sent or settled; null = to send), ResolvedNotifiedAt
  (the "back to normal" message was sent or skipped). Resolved incidents are deleted after
  `Alerts__KeepResolvedDays` (30).
- **AlertChannel**: Id, UserId, Name, Type (`Webhook`/`Ntfy`/`Email`), Enabled, ProtectedSettings (Data
  Protection, purpose `ASync.AlertChannel.Settings.v1`, JSON of an `AlertChannelSettings`), CreatedAt,
  UpdatedAt, LastSentAt, LastOk, LastError.
- **AlertSettings** (key UserId, made on demand): GraceFactor, MinimumGraceHours, FailureThreshold,
  ReminderHours (each null = the server default), LastSentAt (reminders count from it), LastFailedAttemptAt.

Implemented (gap item 4, deleting folders and users), in `src/ASync.Core/Models/PurgeJob.cs`:

- **PurgeJob**: Id (Guid v7), RequestedByUserId (who sees it), OwnerUserId, OwnerName, FolderId, FolderName,
  StorageBackendId, StorageType + ProtectedStorageSettings (a copy of the back-end's protected settings),
  SharedStorage, RootPath, Mode, Status (`Pending`/`Waiting`/`Running`/`Done`/`Failed`), FilesDeleted,
  BytesDeleted, FilesLeft, Message, CreatedAt, StartedAt, FinishedAt, UpdatedAt. No foreign keys: it outlives
  the folder and, after an account deletion, the owner's back-ends. Finished jobs are deleted after 30 days.

Implemented (gap item 6, large files), in `src/ASync.Core/Models/UploadSession.cs` (see "Large files"):

- **UploadSession**: Id (Guid v7), FolderId and DeviceId (both cascade), Path (unique per folder and device),
  Size, LastModified (Unix ms, nullable), PartSize, Handle (what the back-end returned when it began: an S3
  upload id, or a staging name), BackendVersion (the back-end row's `UpdatedAt` then), CreatedAt, UpdatedAt
  (the last acknowledged part; idle sessions are aborted after `Uploads__AbandonAfterHours`).
- **UploadSessionPart** (key SessionId + Number, cascade): Size, Sha256, Token (the S3 ETag), CreatedAt.

Implemented (gap item 7, usage, quotas and health), see "Storage usage, quotas and health":

- **FolderUsage** (key FolderId, cascade with the folder; `src/ASync.Core/Models/FolderUsage.cs`): Bytes, Files (the
  last usage scan: everything under the folder's root), HistoryBytes (plain folders: the part under `.async/`),
  DataBytes and Snapshots (standard-encryption Backup folders: distinct chunk content before compression, from the
  index; open-layout Backup folders: Snapshots only, and Files without `.async/`), PendingBytes (uploads the gateway accepted since the scan), ScannedAt (null = never counted), ScanError,
  UpdatedAt. Used = Bytes + PendingBytes.
- **AppUser.QuotaBytes**: the most the person may store over all their folders (null = no limit).
- **AlertIncident**: FolderId is now nullable (quota and storage problems are not about one folder), plus
  StorageBackendId (cascade with the back-end) and StorageBackendName.

The server keeps no index of file contents: snapshots live in the repository on the back-end, and Mirror/TwoWay
state lives in each device's `sync-state.json`.

Implemented (M4-2, background work and push; migration `PushTargetsAndRunConditions`):

- **FolderDevice**: run conditions UnmeteredOnly, ChargingOnly, BatteryNotLow (default false; see "Run conditions").
- **Device**: PushTarget (the UnifiedPush endpoint, up to 2000 characters; a capability: anyone holding it can wake the
  app, so people only see its host), PushType (`UnifiedPush`; relay/APNs/FCM tokens later), PushRegisteredAt, and the
  last wake-up: LastPushAt, LastPushOk, LastPushError.

Implemented (task 18, adding folders from the apps; migration `DevicesAddFolders`):

- **Device.MayAddFolders** (bool): the device may create folders of its owner with itself attached, and join and leave
  the owner's folders. Set at enrollment: true for a one-time code and the device-code flow, false for a reusable code;
  false for every device from before the migration (the person switches it on, see "Adding folders from the apps").
- `Folder.CreatedByDeviceId`/`CreatedByDeviceName` (where a folder made by a device came from) were dropped in the
  cleanup (migration `DropFolderCreatedByDevice`): nothing read them.

Implemented (task 27, presets and per-device ignore rules; migration `DeviceExcludes`; see "Folder presets and ignore rules"):

- **FolderDevice.Excludes** (text[], default empty): what this device ignores in the folder besides `Folder.Excludes`, patterns
  relative to its LocalPath. Always empty on Photos, Contacts and Calendars folders.

Implemented (task 19, photos and videos; migration `PhotosMediaSelection`; see "Extra data sources"):

- **FolderDevice** of a Photos folder: MediaSelectionJson (jsonb, a `MediaSelectionDto`: all, or albums by stable id with their names
  then, plus since, include videos, include screenshots; null on other kinds) instead of the local path (stored empty), and what its
  last successful backup holds: MediaPhotos, MediaVideos, MediaBytes (null = no report yet).
- **Device**: MediaAlbumsJson (jsonb, the last album list it reported: id, name, photo and video counts, path), MediaAlbumsAt,
  MediaAccess (`Full`/`Partial`/`None`/`Unsupported`, what it could read then).

Implemented (task 20, contacts and calendars; migration `ContactsCalendarsCollections`; see "Contacts and calendars (task 20)"):

- **FolderDevice** of a Contacts or Calendars folder: the same MediaSelectionJson column holds a `CollectionSelectionDto` (all, or
  accounts / calendars by stable id with their names then, plus `pastDays` for calendars), and MediaPhotos / MediaVideos / MediaBytes
  hold what its last backup holds: contacts or events, accounts or calendars, bytes. The folder's kind says which; no new columns.
- **Device**: CollectionListsJson (jsonb, the last contact-account and calendar lists it reported, keyed by kind: `{collections, access,
  items, at}`; names and counts only).

Implemented (task 26, the wait after local changes; migration `FolderChangeDelay`; see "Change tracking and full rescans"):

- **Folder.ChangeDelaySeconds** (the quiet period, default 5 = the old fixed debounce, 1 s–1 day) and
  **ChangeMaxDelaySeconds** (the cap after the first unsynced change, default 600, between the quiet period and 1 day;
  `ChangeDelayDefaults`). Database defaults, so folders from before the migration behave as before plus the cap. In
  `FolderDto`, `SaveFolderRequest` and `DeviceFolderDto`. The devices' "changes waiting until" is not stored: it is kept with
  their hub connection (`DeviceConnections`) and added to `FolderDeviceDto.ChangesWaitingUntil` by `GET /api/folders`. So are
  a run in progress and a wait for the run conditions (`FolderLiveStateDto`: `FolderDeviceDto.RunningSince`, `Waiting`).
- **Folder.FullRescanHours** (migration `FolderFullRescan`, default 12, 1–720): how often devices that follow recorded changes
  scan the folder in full anyway (see "Change tracking and full rescans"). In the same three DTOs.
- **FolderChange** (migration `FolderChangeLog`; `src/ASync.Core/Models/FolderChange.cs`): Id (bigint identity: the sequence),
  FolderId (cascade with the folder), Path (up to 1000), DeviceId (null = the server), At; indexes (FolderId, Id) and At. Plus
  **Folder.ChangesTrimmedThrough** (bigint, the highest sequence trimmed from the folder's log).

## Auth

- **People** (web UI): copied from abook. A 15-minute JWT access token is kept in page memory. An httpOnly
  refresh cookie scoped to `/api/auth` is rotated on each use, and reusing a *rotated* one (past a 30-second
  grace for parallel tabs) signs the user out everywhere. A cookie revoked by signing out or by a password change
  is just refused: otherwise the first browser to come back after a password change would sign out the one that
  changed it. The signing key comes from `Jwt__SigningKey`, or is generated and stored in `ServerSecrets` (with
  a warning and the `secrets show` command).
- **Roles:** `Admin` and `User` for people, `Device` for devices. People's endpoints use
  `[Authorize(Roles = Roles.Users)]`, so a device token can never manage the account (users, devices,
  enrollment codes). The one widening of a device's rights so far: with its *May add folders* flag (task 18) a device
  may create a folder of its owner with itself attached, and join and leave the owner's folders, on device endpoints
  of their own (`/api/sync/folders`, `…/options`, `…/{id}/join`, `…/{id}/leave`); see "Adding folders from the apps"
  for what it can and cannot reach.
- **OIDC** (optional, `Oidc__Authority` + `Oidc__ClientId`):
  1. `/api/auth/oidc/login` challenges the provider using code flow with PKCE.
  2. `/api/auth/oidc/callback` is handled by the middleware, which keeps the answer in a 5-minute `External`
     cookie.
  3. `/api/auth/oidc/complete` maps `sub` to `AppUser.OidcSubject`, issues the normal refresh cookie and
     redirects to `/`.
  - Unknown subjects become new accounts when `Oidc__AutoCreateUsers` is set (the default). The first account
    on an empty server becomes admin.
  - Existing local accounts are **never** linked by username or e-mail, because that would let whoever
    controls the provider take them over.
- **Own password** (`POST /api/auth/password {currentPassword, newPassword}`, people only): the current password
  is checked like sign-in, the new one follows the admin rule (`AccountRules.ValidatePassword`, 8 characters).
  All the person's refresh tokens are revoked and this browser gets a new one, so every other browser is signed
  out and this one stays (an open tab elsewhere keeps its access token until it expires, at most 15 minutes).
  Devices are unaffected. Accounts without a password (single sign-on only) get 400: they have nothing to
  re-authenticate with, and letting a browser session set a password would turn a stolen session into a
  credential that outlives the provider's sign-in. An admin can still set one (`PUT /api/users/{id}/password`).
  The UI is the *Account* page (sidebar).
- **Deleted accounts:** `OnTokenValidated` also looks up the person behind every people's token
  (`IUserRepository.ExistsAsync`), so a deleted account's access tokens stop at once, like a revoked device's.
- **Rate limiting:** login, register, own password change, recovery-key issue and all `/api/device-auth/*`
  endpoints except poll and self allow 30 requests a minute per IP. Behind a reverse proxy, set
  `TrustForwardedHeaders=true`.

## Device provisioning

A device generates an ECDSA P-256 key pair and keeps the private key in the OS keystore. That is the Secure
Enclave or Keychain on Apple platforms, the Android Keystore on Android (generated inside it, non-exportable, StrongBox
or TEE; its DER signatures converted to P1363: see "Android app (M4-1)"), DPAPI on Windows, and libsecret or a
0600 file on Linux and the CLI. The server stores only the public key, as base64 SubjectPublicKeyInfo. The
code lives in `Services/DeviceProvisioningService.cs` (API: `DevicesController` for people,
`DeviceAuthController` for devices).

1. **Enrollment code (QR code):**
   1. The user clicks *Add device*: `POST /api/devices/enrollments`.
   2. They get a code like `K7QD-M2XP-9RWA`, shown as text and as a QR code holding
      `async://pair?s=<PublicUrl>&c=<code>`, which the dialog also offers as *Open in the ASync app* and *Copy link*.
      `PairingLink` (Contracts) makes and reads it for the server, the apps and `async-cli enroll <link>`. An opened link
      only fills in the form: the person sees the server and presses Enroll, since any web page can open one.
   3. The app sends `POST /api/device-auth/enroll {code, name, platform, publicKey}`.
   - Codes are single-use, last 10 minutes and are stored hashed.
   - `Reusable` codes (validity up to 30 days, use counted) are meant for scripted installs of CLI agents. Devices
     enrolled with one start with *May add folders* off; with a one-time code or the device-code flow, on (task 18).
   - Codes are matched ignoring case, spaces and dashes. The alphabet has no 0/O/1/I/L/U.
   - The code is claimed with a conditional `UPDATE` inside a transaction, so concurrent use of a one-time
     code yields one device.
2. **Device code (headless, RFC 8628 style):**
   1. The device calls `POST /api/device-auth/device-code {name, platform, publicKey}` and gets back
      `deviceCode` (a 256-bit secret), `userCode` (`ABCD-EFGH`), a `verificationUri`
      (`/devices/approve?code=…`) and a 5-second interval.
   2. The user opens the link and signs in if needed (the login page honours `?next=`). They see the device's
      name, platform and code, and approve or deny it with `POST /api/devices/approvals`.
   3. The device polls `POST /api/device-auth/device-code/poll` until the status is `Approved` (which includes
      its deviceId), `Denied` or `Expired`. The request lives 15 minutes and is decided once.
3. **Sign-in (every 15 minutes):**
   1. The device calls `POST /api/device-auth/challenge {deviceId}` and gets a nonce that is single-use, kept
      in memory and valid for 2 minutes. The call answers for unknown ids too, so it doesn't reveal which ids
      exist.
   2. The device sends `POST /api/device-auth/token {deviceId, nonce, signature}`.
   - The signature is ECDSA-SHA256 in IEEE P1363 form over `DeviceAuthMessage.Build(deviceId, nonce)` =
     UTF-8 `async-device-auth:v1:{deviceId}:{nonce}`.
   - The result is a JWT carrying role `Device`, the owner as `NameIdentifier`, and a `device_id` claim. It
     also updates `LastSeenAt` and `AppVersion`.
4. **Revocation:**
   - `DELETE /api/devices/{id}` sets `RevokedAt`.
   - `JwtBearerEvents.OnTokenValidated` checks `IsActiveAsync` for every device token, so a revoked device's
     current token stops working immediately, not after up to 15 minutes.
   - Revoked rows are kept and shown as "Removed devices". Their folder memberships stay too (adding a computer or phone
     again makes a new device): the Folders page marks them *Removed device* and offers *Move to…* (the add-device form
     filled from the removed one's path, direction, ignore list, selections and conditions; once the new device is attached
     the removed one is detached) instead of *Edit*, which the server refuses for a revoked device with a message saying so.
   - The device's live-updates connections are closed (`DeviceConnections.Abort`), after sending it
     `device.revoked`: an aborted connection is not always noticed at once (the client would only see it after
     its 30-second server timeout), so the agent checks its sign-in as soon as the event arrives and stops.
4. **Reclaiming after a reinstall** (`POST /api/devices/{id}/reclaim {deviceId}`, the Devices page's *Reclaim…*): a
   reinstalled app enrolls as a new device ({id}); its owner says which earlier device it is (same platform, active or
   removed, not itself folded into another). The earlier device keeps its id, so its memberships, backup snapshots (their
   `Source` is the device id), alerts and settings carry on. `DeviceProvisioningService.ReclaimAsync`: the earlier device
   takes the reinstall's public key, app version, push registration and reported albums/calendars, and is active again;
   the reinstall is revoked with `Device.ReplacedById` = the earlier one. `IDeviceRepository.ReclaimAsync` (one
   transaction) moves the reinstall's memberships to the earlier device where it is not in the folder yet and drops the
   rest. Both devices get `device.revoked` and are disconnected. The agent connects again by itself: SignalR does not
   reconnect a connection the server closed, so its `Closed` event starts `SyncAgent.KeepConnectingAsync` (not when revoked).
   - **Sign-in follows the replacement:** a challenge for a revoked id with `ReplacedById` (up to 5 hops) is verified with the
     replacement's key over the id the client signed, and the token is for the replacement. `DeviceTokenDto` carries
     `DeviceId` and `DeviceName`; a client whose id differs switches (`AsyncApiClient.IdentityReplaced`: `AgentRuntime` and the
     CLI store it), and the agent reloads its folders. Clients from before this ignore the fields and keep the old id, which
     still signs in (as the earlier device), so they keep working; they only show the reinstall's name until updated.
   - Whatever installation still held the earlier device's previous key cannot sign in any more; its current access token
     lasts until it expires (up to 15 minutes; `OnTokenValidated` checks the device, not the key).
   - The web UI hides folded reinstalls from "Removed devices" (`DeviceDto.ReplacedById`).
- `PublicUrl` (env) sets the address put in QR codes and links. Without it the request host is used.
- `CleanupScheduler` (hourly) deletes sessions and codes that expired more than 7 days ago.
- Challenges live in `IMemoryCache`. Running several server replicas would need a shared cache.

Planned: certificate pinning (`fp=` in the pair URI) for self-signed servers; the push target is registered
right after enrollment.

### Apps that are too old

`ClientRequirements` holds the oldest app version the server works with: `BuiltIn` (1.0.0; raise it in the commit that drops support for older apps)
or a higher `Clients__MinimumVersion` (not above the server's own version, which would lock out every app: the server does not start then).
- **Where it is checked:** `enroll` and `device-code` (before the code is used up) and `token`, after the signature: every device passes there at least
  every 15 minutes, and apps have always sent their version there. The answer is **426** with `UpdateRequiredDto` (`message`, `minimumVersion`). An
  app without a readable version is let through. Tickets iOS already has stay good; the app gets no new ones.
- **The client** (`AsyncApiClient.UpdateRequired`, `UpdateRequiredException`): keeps the refusal, asks again after 5 minutes at the earliest, clears it when
  a sign-in works. The agent keeps running (unlike a removed device): `AgentStatusDto.RequiredVersion`, and `AgentRuntime.UpdateRequired` once per app
  version and minimum (`update-required` in the config directory), which the phones show as a notification, also without the app open.
- **The app:** a banner without *Later* (`UpdatesViewModel.RequiredVersion`): install, check for updates, or open the download page, depending on what this copy
  can do; no "Sync failed" notifications meanwhile. `async-cli status` has an *Update:* line. Apps before 1.10 show the message as the reason of
  their failed runs.
- **The web UI:** `DeviceDto.RequiredVersion`: *Update needed* on the Devices page.

## Storage back-ends (M1)

`IStorageBackend` (`src/ASync.Engine/Storage`) is the only thing the layouts need. It has six methods:
Stat, List (flat or recursive), OpenRead (with a byte range), Write, Delete and Move, plus an optional seventh,
`DeleteDirectoryIfEmptyAsync` (a default no-op), used after deleting a tree of files so a purge leaves no empty
directories behind: Local, SFTP and SMB remove the directory only if it is empty; WebDAV lists it first,
because its DELETE on a collection is recursive; S3 deletes a leftover directory marker (SeaweedFS keeps
"directories" visible otherwise). `StorageTree.DeleteAsync` deletes a whole tree (see "Deleting folders and
users").
- Paths are `/`-separated, relative to the back-end root, and normalized by `StoragePath`, which rejects
  `.` and `..`.
- Directories are implicit: writing creates parents.
- Writes are atomic: back-ends write to a temporary name (`*.async-tmp`, hidden from listings) and then
  rename, or use atomic uploads (S3). The temporary name is never made from the file's own, which may already be as long as
  the file system allows (255 bytes on Linux); a name that must be added to goes through `StoragePath.FitName`.
- **Part uploads** (`IPartUploadBackend`, optional, `src/ASync.Engine/Storage/PartUploads.cs`): Begin (→ a
  handle), WritePart (number, offset; writing a part again replaces it), Complete (all parts, in order; the file
  appears at once, like a write), Abort, and AbortStaleParts (leftovers no listing shows). No state in memory
  between calls: the caller keeps the handle and the parts, so an upload continues on another connection or
  after a restart. Local, SFTP and SMB write each part at its offset into a hidden
  `.<handle>.async-tmp` next to the target and rename it at the end; S3 uses a multipart upload; any other
  back-end (WebDAV) gets `StagedPartUploads` from `PartUploads.For`: parts as files in a hidden
  `.<handle>.async-tmp/` directory, joined by streaming them into one ordinary write at the end (one more read
  and write of the file on the back-end). `PrefixedBackend` passes them through.
- **Streaming:** no back-end holds a whole file in memory or on the server's disk. SFTP and SMB read in 4 MB
  chunks (`RangeReadStream`), each under the connection's gate, instead of copying the file to a temp file
  first; writes stream from the caller's stream (S3's `TransferUtility` sends 16 MB parts, even for streams of
  unknown length).
- Every back-end passes the same conformance suite (`BackendConformanceTests`), including part uploads and a
  large object (24 MB by default; `ASYNC_TEST_LARGE_MB` raises it, e.g. 6000 to go past S3's 5 GB copy limit
  on a server with the space for it).

| Type | Implementation | Notes |
|---|---|---|
| `Local` | `LocalBackend` | Admin-only, and only under `Storage:LocalRoots` (default `/data`, the Docker volume) |
| `S3` | `S3Backend` (AWSSDK.S3 4) | Any S3-compatible service. The SDK's default request checksums are turned off for compatibility. The file mtime is kept in `x-amz-meta-mtime`. Move = copy + delete; objects over 5 GiB (`MultipartCopyThreshold`) are copied with UploadPartCopy in 512 MB parts (4 at a time, at most 10,000), metadata included. A missing bucket is reported clearly; ASync never creates buckets |
| `WebDav` | `WebDavBackend` (HttpClient) | PROPFIND Depth 1, walked level by level. Uploads go to a temporary name, then MOVE with `Overwrite: T`. MKCOL creates parents. `X-OC-Mtime` sets the mtime on Nextcloud. Automatic redirects are off, because HttpClient drops the auth header on redirect |
| `Sftp` | `SftpBackend` (SSH.NET) | Password or OpenSSH key. Host key pinned by SHA-256 fingerprint: trusted on first use, and pinned on the first successful test of a saved back-end. Writes use posix-rename |
| `Smb` | `SmbBackend` (SMBLibrary) | Managed SMB 2/3, no mount needed. Always port 445. Rename uses `FileRenameInformation` with replace |

- `PrefixedBackend` scopes a back-end to a sub-directory. It is used for an S3 bucket prefix and for each
  user's own directory on shared back-ends (`Folder.StorageArea`, see "Users' directories on shared storage").
- **Management** (`StorageBackendService`, `/api/storage-backends`):
  - Users manage their own back-ends. Shared back-ends, and all Local ones, are admin-only.
  - Settings are polymorphic JSON (`StorageSettings`, `type` discriminator), encrypted with Data Protection.
  - Secrets are write-only. Responses list which ones are set, and an update that leaves one empty keeps it.
  - A connection test may reuse stored secrets only for a back-end the caller can edit, so a user cannot send
    a shared back-end's password to a host of their choosing.
  - A test writes, reads, lists, renames and deletes a file under `.async-check/`.
- **Test servers:** `docker-compose.test.yml` runs SeaweedFS (S3 — MinIO no longer publishes Docker Hub
  images), atmoz/sftp, Apache WebDAV and Samba. `scripts/test-backends-env.sh` exports the `ASYNC_TEST_*`
  variables. Without them the remote tests are skipped. Each service has a health check that passes only once it
  serves requests (S3: an object can be written; PostgreSQL: over TCP, not the socket of the initdb server), so
  `up -d --wait` returns when the stack is usable. Started cold, SeaweedFS refuses connections for about 10 s.
- **Known gap:** a back-end can be pointed at hosts on the server's private network (SSRF). That is fine for
  self-hosting with trusted users; a multi-tenant deployment would need an allow-list.

## Open layout (tasks D1, D2)

The format and its reasons are in `docs/design/open-layout.md` (the reference). In short: the folder is the tree on its
storage; `.async/layout.json` marks it; `.async/history/` is a repository of format v2 (`RepositoryConfig.CurrentVersion`)
whose snapshots point at files by a keyed file id (`TreeNode.Hash`) while the bytes are still in the live tree; a file a
backup replaces or deletes is moved into `.async/history/pending/` (one copy, no second upload) and a prune packs it.
Encrypted folders (`Transport`, `EndToEnd`) encrypt names (SIV, Base32) and contents (64 KiB AES-GCM blocks) with keys
derived from the history store's keys (`Engine/Open`: `OpenKeys`, `NameCipher`, `ContentCipher`, `EncryptedTreeBackend`).
An unencrypted folder's history store has a `KeyKind.Open` key file, so it opens without a secret.

- **Which folders:** every new folder of every kind and mode (`FolderService.CreateAsync` sets `Folder.Layout = Open`).
  An earlier version's repository found in the directory of a new encrypted Backup folder is taken over in the
  repository layout (`BackupRepositoryService.SetUpAsync`), to be converted. The migration `OpenLayout` makes existing
  Mirror and TwoWay folders `None`/`Open` (their tree was already plain; `Transport` only meant TLS for them) and leaves
  Backup folders `Repository`.
- **Set-up:** the server makes the layout and history store of `None` and `Transport` folders when the folder is created
  (`SetUpAsync`; `Transport` with a server key and a recovery key, as before); a device makes an end-to-end one with
  `init-encryption` (or the app's set-up), in any mode, and the folder's other devices unlock it. An unencrypted
  directory that already holds files (or an earlier unencrypted ASync folder) is adopted as it is.
- **Uploads before the history:** `OpenBackupJob` reads the index, the newest snapshot and its trees beside the run (`Repository.ParallelReads` = 6 through
  the gateway; 1 for the server's own storages). New files go first in a Backup plan (`FolderSyncer.NewFilesFirst`) and need none of it; replacing or
  deleting a file waits for it (`PreserveAsync`), as do the sidecars and the snapshot. A run while the photo library is still being read does not read the
  history unless it replaces something. The listing `OpenMedia.PlaceAsync` made serves the sync too (`SyncOptions.Listed`).
- **Backup runs** (`Client.Core/Sync/OpenBackupJob`): `FolderSyncer` in `SyncMode.Backup` (uploads local changes; keeps
  files that appeared on the storage; deletes on the storage only what this device put there and is unchanged;
  `SyncOptions.Preserve` moves a replaced or deleted file into `pending/` instead of making a version), then
  `SnapshotRunner` snapshots the whole live tree (unchanged files by size and time, others hashed from the local copy
  when it matches). All devices of a Backup folder share the one tree: last writer wins.
- **Preserve** (`OpenFolder.PreserveAsync`): the live file is the snapshot's when it has the node's size and time, or the
  node's size and file id (read once: a copy of the storage that lost modification times still keeps the version).
- **Photos** (`Client.Core/Media`): `MediaTree.Placement` puts each asset at `PathTemplates.Render(template, …)`; a taken
  path gets a suffix (`IMG (2).jpg`); a file already at the path with the same size and time, or the same SHA-256, is
  adopted (`OpenMedia.PlaceAsync`, state in the device's `media.json`). Extra resources (Live Photo video, edits) go
  beside the original as `stem.role.ext`. Each asset's sidecar is `.async/media/<original path>.json`, written after the
  sync and snapshotted with the tree (`OpenFolder.IsSnapshotted`). A template change applies to new photos only.
  **Contacts and Calendars** keep their tree (a directory per account or calendar, `account.json`); generated files are
  uploaded when their hash changes (`BaseEntry.Hash`). Restorers (`MediaRestorer`, `CollectionRestorer`) read through
  `Repository.OpenFileAsync`, from open-layout and repository-layout snapshots alike.
- **Mirror/TwoWay** keep `.async/versions` and `.async/trash` as in the plain layout; an encrypted one (server key or
  end-to-end) is read and written through `EncryptedTreeBackend` (devices: `RepositoryAccess.OpenFolderAsync(...).Live`;
  the server's file browser: `PlainFileService.OpenAsync`; the document catalog: `DocumentCatalog.TreeAsync`).
- **Adoption by hash:** a device file first seen with the same path and size as a storage file is recorded as synced when
  the times match or the contents do (Backup and Mirror Upload; TwoWay compares and makes a conflict copy otherwise).
  The storage side's SHA-256 comes from the gateway, `GET api/sync/folders/{id}/storage/hash?path=` (device role, the
  folder's devices only; the server reads the file), through `IContentHashing` on `RemoteStorageBackend`; other
  back-ends read the file.
- **Reading snapshots:** `Repository.OpenFileAsync(node, path)` reads a file from its packs, its contents entry, the
  pending store or the live file (verified against its file id); a file changed outside ASync since is reported lost
  (and by `check`). The server's snapshot browser, `RestoreRunner`, `SnapshotRangeReader` and the CLI's offline `--repo`
  (which finds `.async/layout.json`) use it. Open-layout snapshots have the folder as their `Source` (`"folder"`), converted
  ones keep their device's id; a restore that names no snapshot takes `Repository.DefaultSnapshot`: the newest of this
  device or of the folder, else the newest (CLI `restore`, the apps' photo and collection restores).
- **Server-side work** on `.async/history`: `BackupRepositoryService.OpenHistoryAsync`/`HistoryOf` (snapshots,
  prune/check, usage, recovery keys), purges (its `locks/`). The server maintains `None` Backup folders as well as
  `Transport` ones.

### Conversions

`Engine/Open/OpenLayoutConverter` (resumable; its state is `.async/convert.json`):
- **Repository → open** (`FromRepositoryAsync`): the repository moves into `.async/history` (keys first, `config` last),
  the chosen snapshot (default the newest) is written as the live tree, and every snapshot stays restorable. Encrypted
  repositories stay encrypted or become `None` (an Open key file replaces the others).
- **Encrypted ↔ none, in place** (`ChangeEncryptionAsync`): every live file and every `.async/` file is rewritten under its
  new name and the old one deleted; whether a name decrypts tells done from to-do, so a resumed job needs no list. Then
  the key files change. `None` → encrypted keeps the history's keys (which anyone with the storage could read until
  then): the web dialog says so; starting a new history store instead is not built (a follow-up, see the cleanup's final
  report). Server key ↔ end-to-end goes through `None`.

The server side is `Api/Services/ConversionService` and `HostedServices/ConversionWorker`: `POST api/folders/{id}/convert`
(owner) starts a job and stores it in `Folder.ConversionJson`. The server runs the jobs it holds the key for (`None`,
`Transport`), one at a time, retried every minute and continued after a restart; progress is saved every 2 s and
announced with `folder.status`. A job that involves end-to-end encryption waits for a device: `async-cli convert`
(`Client.Core/Sync/DeviceConversion`) runs it and reports to `PUT api/sync/folders/{id}/conversion` (device role,
members only); its end changes the folder's layout and encryption. A device removes the emptied directories through the
gateway's `DELETE api/sync/folders/{id}/storage/directory?path=` (`DeleteDirectoryIfEmptyAsync`; nothing happens to a
directory that still holds something). While a job runs, `DeviceFolderDto.Paused` is true
and the server skips the folder's prune and check. Going to `Transport` makes the server and recovery key files at the
start; the recovery key is shown once. An earlier version's Mirror or TwoWay folder without `layout.json` is adopted
first.

### Users' directories on shared storage

A shared back-end keeps each user's folders in a directory of their own, named by `StorageBackend.UserFolders`: `UserName`
(`<root>/alice`) or `UserId` (`<root>/users/5`, the only one before 1.11). `Storage__UserFolders` (`Options/StorageOptions`, default
`UserName`) is only the default for a **new** back-end. `UserAreaService` turns the setting into a path:
- The name is made safe for every back-end (`DirectoryName`: no separators, hidden or reserved names).
- Two users' directories never overlap, compared without case (SMB, macOS): the second gets `-<id>` appended. `UserArea` rows are kept
  when a user is deleted, since their data may still be there, so nobody else is given the directory. A new server has no rows and
  takes up the directories it finds under the same names.
- Every folder stores its own directory (`Folder.StorageArea`; purge jobs have a copy). Changing the setting moves nothing: it applies
  to new folders, and `FolderDto.MoveTo` then says where an existing one can be moved. The migration gave existing folders `users/<id>`.

**Moving** (`POST api/folders/{id}/move`, owner; `FolderMoveService`) is a conversion of the kind `Location` in the same
`ConversionJson`, run by `ConversionWorker`. Nothing is decrypted, so the server moves end-to-end folders too. A device that saw a half-moved
tree would take the missing files for deleted ones, so:
1. The devices pause; the job waits (retried every minute) while a device holds the lease or the repository has a live lock.
2. `FolderBackendCache` is the only way to a folder's storage. The job holds the folder there: new uses are refused
   (`FolderMovingException`, 503), and those under way are waited for (requests count until they are answered). Unfinished uploads are aborted.
3. `FolderConversionDto.Moving` is saved before the first file moves, so the folder stays closed after a restart too.
4. `StorageTree.MoveAsync` moves file by file (a rename; on S3 a copy inside the service), which also resumes a job that broke off.
5. `StorageArea` changes and the folder opens again. A request that loaded the folder before the move is refused.

It is refused up front when files, another folder or a running purge are at the target. A folder cannot be deleted while its files move.
Devices are never sent the kind `Location` (apps before 1.11 cannot parse it), only `Paused`.

A new path, bucket or share for a back-end that holds folders is refused (409) unless the request says `DataMoved`: the files do not
move with the setting. Another host name for the same path is allowed.

### Hashes of stored files

`FileHash` (table `FileHashes`, key folder + SHA-256 of the path): size, modification time as the storage tells it, and SHA-256 **of the bytes as stored**, so
encrypted folders, end-to-end ones too, are checked without a key. For a file uploaded in parts it is the SHA-256 of the parts' hashes with `PartSize`
(`Engine/Storage/ContentHash`), known without reading the file again. Not kept for `.async/history/` (packs are named by their hash) and
repository-layout folders.
- **Recorded** by `FileHashes` in the gateway: single PUTs, ticket uploads, completed part uploads; it follows `move` (incoming → place →
  versions/trash) and `delete`. What the server writes itself (conversions) clears the folder's hashes; the next check records them.
- **Uploads:** the device sends `X-Content-SHA256` with a single PUT too; another content is answered 422 and sent again, so a small file that
  changes while it is sent is never stored mixed. A large one can be, until the next run sees its new time and replaces it.
- **Downloads:** reads carry `X-File-SHA256: <hash>;<size>;<mtime>;<part size>`. `FolderSyncer` compares it when size and time are those of the version it
  downloads; a mismatch fails that file and leaves the local one alone. (Encrypted folders authenticate the content anyway.)
- **The check** (`FileCheckService`, run by `FolderMaintenanceService` with the folder's `CheckIntervalDays` and `CheckReadDataPercent`, for every type):
  same time but another size or hash = damaged (read twice first); another time = changed outside ASync, recorded anew. The files not read for
  longest go first. Files without a hash are read once, at most an hour per check, continued daily (`Folder.FilesWithoutHash`); a Backup folder's are
  compared with the newest snapshot's file ids, so damage from before is found. Result in `LastFileCheck*`, the folder's pill and the
  `CheckFailed` alert.
- **Not covered:** devices still notice local changes by size and time. A program that changes a file and puts both back is not seen.

### Old formats (existing folders and conversion only)

New folders never get the repository layout, and nothing writes a new repository. What remains of it is reachable only
for Backup folders that already have one, and for their conversion: `BackupJob` and `BackupRunner` (their backups until
converted), the take-over of a repository with its recovery key (`CreateOrAdoptAsync`, `SetUpAsync`), and the readers
of repository-layout snapshots (snapshot browser, restores, maintenance, `MediaRestorer`/`CollectionRestorer` on
`Source != "folder"` snapshots). The "plain layout" below lives on as the versions and trash of open-layout Mirror and
TwoWay folders.

### Moving from Nextcloud

Point a storage back-end at the Nextcloud (WebDAV) or its data directory, and create a folder on the existing directory
without encryption: the tree is adopted as it is (`layout.json` and an empty history store are added). The first run on
each device lists the tree and records every file it already has (same size, and the same time or the gateway's hash)
without uploading it; the first snapshot reads the device's copies. Nextcloud keeps showing the files, and files it adds
are kept (Backup) or synced (TwoWay). To encrypt afterwards, use *Convert…*.

## Repository layout (M1; existing Backup folders and their conversion only, see "Old formats")

A self-contained, encrypted, deduplicated store (`src/ASync.Engine/Repository`). All the data and the wrapped
repository keys are on the back-end, so with the storage and a key the person holds, any repository can be
restored without the server and its database:

- **End-to-end folders:** their key files are wrapped by the passphrase and the recovery key.
- **Transport folders:** a key file wrapped by a random server key (`KeyFile.ForServerKey`; the key is in
  `Folder.ProtectedRepositoryKey`, encrypted with Data Protection, whose key ring is in PostgreSQL), plus one
  wrapped by a recovery key that is shown to the person once. See "Recovery of Transport folders" below.
  Folders created before recovery keys (v0.1.4) have only the server key file until their owner makes a
  recovery key; until then they depend on the database.

```
config               plaintext JSON: format version, id, chunker parameters
keys/<id>            repository keys wrapped by a passphrase (PBKDF2-SHA256, 600k), recovery key or server key
data/<xx>/<pack>     packs: encrypted blobs | encrypted header | header length (4 bytes LE); pack id = SHA-256
index/<id>           encrypted: pack → blob entries (rebuildable from pack headers)
snapshots/<id>       encrypted snapshot (id = Guid v7, time-sortable)
locks/<id>           encrypted lock files: shared (backup, restore) or exclusive (prune); stale after 30 min
```

- **Keys:**
  - Two 256-bit keys: the encryption key and the id key.
  - Blob id = HMAC-SHA256(id key, plaintext), so stored data reveals no known-file hashes.
  - Every object is version (1) | salt (16) | nonce (12) | AES-256-GCM ciphertext | tag (16). The key is
    HKDF(encryption key, salt), so random nonces never repeat under one key.
  - Whole objects are bound to their kind (associated data `async-object:<kind>`).
- **Blobs:** a flag byte (raw or Brotli quality 3, kept only when at least 5% smaller), then encryption.
  Packs are flushed at 16 MB, with data and tree blobs kept in separate packs.
- **Chunking:** FastCDC with normalized chunking: min 512 KiB, average 1 MiB, max 8 MiB.
  - The gear table is derived from SHA-256 of fixed text, and the 64-bit hash's top bits are used as the
    mask.
  - **Changing the table or the parameters changes every chunk id**, so treat them as part of the format.
- **Trees:** one JSON blob per directory, with nodes sorted by name, so an unchanged directory produces the
  same blob. Nodes store size, mtime (Unix ms), the Unix mode, and content blob ids or a subtree id.
  Symlinks are stored and never followed.
- **Backup** (`BackupRunner`):
  - Takes a shared lock and reloads the index, to deduplicate against everything stored.
  - With a parent snapshot, files with the same size and mtime are reused without being read.
  - Unreadable files go into `Stats.Errors` (the first 100), and the previous version is kept if there was
    one.
  - Exclude patterns work like gitignore (`Glob`).
  - Data is flushed before the snapshot is written.
- **Restore** (`RestoreRunner`): optionally a sub-path only. Each file is written to a temp file and renamed,
  with its mtime and mode restored. Files with the same size and mtime are skipped, so a restore can resume.
  Names that could escape the target are rejected.
- **Maintenance** (`RepositoryMaintenance`):
  - `ForgetAsync(RetentionPolicy)` applies last, hourly, daily, weekly, monthly, yearly and within rules,
    per source. It always keeps the newest snapshot.
  - `PruneAsync` takes an exclusive lock and refreshes it while it works.
    - It deletes unused packs and repacks those more than 30% unused.
    - The order is crash-safe: new packs, new index, then delete old indexes, then delete old packs. A crash
      at any point leaves extra data, never missing data (`MaintenanceTests` crashes it after every single
      write and deletion and then checks and restores).
    - An unreadable snapshot or tree aborts it before anything is deleted.
    - Packs that no index lists (an interrupted backup or prune) are deleted once they are a day old
      (`OrphanGrace`), not sooner: a backup whose lock went stale might still be uploading them.
  - `CheckAsync(readDataFraction)` takes a shared lock (a prune moving data under it would look like damage;
    backups may run). It verifies that every snapshot and tree loads, every used blob is indexed, every
    indexed pack exists with its size and, for a random sample of packs, that the pack matches its id and
    every blob decrypts. Problems are returned as a list, never thrown.
  - `MaintenanceRunner` wraps both into a `MaintenanceOutcome` (ok, busy, one-line message). Busy means a
    `RepositoryLockedException`: not a failure, try later. The server and the devices both use it; see
    "Prune and check" under "Sync".
  - **Known limit:** lock staleness (30 minutes) is judged by the clock of whoever looks. A device whose
    clock is more than that ahead takes a live backup's lock for a dead one and may prune under it. The
    snapshot that backup writes would then be reported by the next check. Server-issued locks would fix it.
- **Key files:** they can be added and removed, but never the last one. Changing a passphrase writes a new
  key file and re-encrypts nothing.

### Recovery of Transport folders

The repository format is unchanged: a Transport repository simply gets a second key file, of the existing
`Recovery` kind (`KeyFile.ForRecoveryKey`, a 256-bit key written as 13 Base32 groups, `RecoveryKey`).

- **At creation** (`FolderService.CreateAsync` → `CreateOrAdoptRepositoryAsync`) the repository is made with a
  server key file and a recovery key file. `POST /api/folders` returns the key once, in `FolderDto.RecoveryKey`
  (`Cache-Control: no-store`); every other answer leaves it null. The server keeps only
  `Folder.RecoveryKeyCreatedAt`. The web UI shows it in `RecoveryKeyDialog` with a Copy button and the offline
  restore command, and asks before the dialog is closed.
- **Later** (`POST /api/folders/{id}/recovery-key {password | confirm}` → `FolderService.IssueRecoveryKeyAsync`):
  the server cannot show the old key (it never had it), so it makes a new one. It opens the repository with
  its server key, adds the new recovery key file, then deletes the previous recovery key files, so exactly one
  recovery key works. Folders from before v0.1.4 get their first key the same way, and the Folders page shows
  them a "No recovery key yet" notice.
  - Owner only (404 for anyone else); `[Authorize(Roles = Roles.Users)]`, so a device token gets 403.
  - People with a password must send it (checked like sign-in, under the `Auth` rate limit); accounts that only
    use single sign-on cannot re-authenticate here and send `confirm: true` instead.
  - The answer carries `storagePath`: the repository's directory relative to the back-end's root (inside
    their own directory, `Folder.StorageArea`, on a shared back-end), which is what an offline restore opens.
  - Replacing a key does not change the repository keys themselves: whoever used an old key to open the
    repository could have kept them. Rotating those would mean re-encrypting everything, which no key file
    change can do.
- **Offline** (`Repository.OpenWithSecretAsync`): tries the secret on passphrase and recovery key files and,
  if it parses as a recovery-key-shaped 256-bit key, on server key files too (what `secrets export-folder-keys`
  prints). `async-cli snapshots|restore --repo <dir>` opens a local directory with it; with
  `--storage <settings.json>` (a `StorageSettings` JSON, as the API takes it) `--repo` is a path on an S3,
  WebDAV, SFTP or SMB back-end, opened with `StorageBackendFactory` (`src/ASync.Cli/Offline.cs`). No identity,
  config directory or server is involved. The secret comes from `--key-file`, `ASYNC_RECOVERY_KEY` or a prompt,
  never from the command line.
- **Taking a repository over** (`SaveFolderRequest.RecoveryKey`, creating a Transport Backup folder): a
  directory that already holds a repository is refused without a key ("already a backup repository … enter its
  recovery key"). With one, the server opens the repository through its recovery key files, refuses an
  end-to-end repository (one with a passphrase key file: it must not become server-readable), adds a server key
  file for a new server key, and deletes the other server key files: the previous server's key went with its
  database, and a stray copy of that database must not keep working. Snapshots, packs and the recovery key stay
  as they are, and devices' next backups use their old snapshots as parents. A key with no repository there is
  refused too. Creating an **end-to-end** Backup folder on a directory that holds a repository marks it ready at
  once (`RepositoryReady`), so its devices `unlock` it instead of running `init-encryption`.
- **Admin export** (`secrets export-folder-keys`, `Auth/SecretsCommand.cs`): prints, for each Transport Backup
  folder, its owner, storage, directory and server key as `folder-<id>=<key>`, using the same Data Protection
  set-up as the server. Trade-off: it is cheap and gives an admin disaster recovery without asking every user,
  and whoever can run it already holds the database and its key ring, so it grants nothing new on that
  machine; but its output is a long-lived secret that opens every Transport folder, it does not cover folders
  created afterwards, and adopting a repository on a new server deletes the exported key's key file. Exporting
  the Data Protection key ring itself was rejected: it is useless without the database rows it decrypts, and a
  database backup already contains it.
- **Logging:** keys are never logged; the server logs only that a key was made or a repository taken over.
  `scripts/e2e-sync.cs` checks the server's log for the keys it saw.

## Plain layout (M1, Mirror/TwoWay without E2E; the versions and trash of open-layout Mirror/TwoWay folders)

`PlainStore` (`src/ASync.Engine/Plain`) keeps real files on the back-end, so a Nextcloud, SMB share or bucket
still shows normal folders:

```
.async/versions/<path>~<stamp>     earlier versions (stamp = UTC time + random suffix, e.g. 20261111T120000123Z-3fa2)
.async/versions/<path>/~<stamp>    the same for a name over 230 bytes, which has no room for the stamp (`PlainStore.IsLongName`)
.async/trash/<stamp>/<path>        deleted files
.async/incoming/<id>               uploads in progress; moved into place when complete
```

- `PutAsync` uploads to `incoming`, moves the old file to `versions`, then moves the new one into place. The
  incoming name is random, or the caller's `uploadKey` (the sync engine derives it from path, size and mtime, so
  an interrupted upload is continued; see "Large files" under "Sync").
- Deletions go to the trash. Versions and trashed files can be restored, and the current file then becomes a
  version.
- `CleanUpAsync(versionsAge, trashAge, maxVersionsPerFile)` enforces retention and removes abandoned uploads.
- `EmptyTrashAsync` deletes the trash (through `StorageTree.DeleteAsync`, one pass). `IsStamp`,
  `VersionStoragePath(path, stamp)` and `TrashStoragePath(stamp, path)` turn a (path, stamp) pair from a client
  into a storage path, validating both, so no client ever names a storage path under `.async/` itself.
- Every deleted file gets its own stamp (random suffix), so a trash directory holds exactly one file. Grouping "by
  deletion" is therefore by time (the web UI groups by minute).
- The web UI's view of all this is under "Web UI: files, versions and trash of plain folders".

## Sync (M2)

**The server is a storage gateway.** Devices run the sync engine themselves, against `RemoteStorageBackend`
(`src/ASync.Client.Core`). That class speaks `IStorageBackend` over `/api/sync/folders/{id}/storage`
(`FolderStorageController`). The server checks that the device belongs to the folder and forwards each call to
the folder's root on its back-end, inside the owner's area when the back-end is shared. As a result:
- the engine is identical everywhere;
- end-to-end encryption happens on the device;
- storage credentials never leave the server.

**Gateway details:**
- **Endpoints:** stat, list, ranged GET, PUT (`mtime` query parameter), DELETE and move, plus resumable
  uploads (`uploads`, see "Large files" below).
- **Errors:** a 404 with `X-Storage-Error: not-found` maps back to `StorageNotFoundException`, a 400 to
  `ArgumentException`, and a 502 to `IOException` (S3 service errors included). A 404 with
  `X-Upload-Error: gone` means the upload session is unknown or expired. A 507 with `X-Storage-Error: quota` is an
  upload over the owner's quota (`StorageQuotaExceededException`, an `IOException`, with the server's message).
- **Uploads:** files up to 32 MB (`RemoteStorageBackend.PartUploadThreshold`) go in one PUT, which the gateway
  buffers (in memory up to 32 MB, otherwise in a temp file) because S3 needs the length up front. A PUT needs a
  Content-Length and is refused above `Uploads__MaxSinglePutMB` (256) with a 413 that says to use parts, which
  bounds the server's temp disk. Larger files go in parts.
- **Connections** are reused per folder (`FolderBackendCache`, closed after 3 idle minutes) and replaced when
  the back-end changes.

**Server model** (`FolderService`, `/api/folders` for people, `/api/sync/folders` for devices):
- **Folder:** Mode, Encryption, Kind, back-end and RootPath are fixed after creation. Interval, excludes,
  retention and versions/trash days can be edited. A `Revision` grows with every change.
- **FolderDevice:** LocalPath, Direction (Mirror only), Paused and the last result. A device edits its own row
  with `PATCH /api/sync/folders/{id}`, and both kinds of edit may send `ExpectedRevision`; a mismatch gives a
  409.
- **Devices adding folders** (task 18, with the device's *May add folders*): `POST /api/sync/folders` creates a folder of
  the owner with the device attached, `…/{id}/join` and `…/{id}/leave` attach and detach the device itself, through the
  same `FolderService` methods as the web UI; see "Adding folders from the apps".
- **Rules:**
  - Folder roots never overlap on one back-end.
  - The Photos, Contacts and Calendars kinds are Backup-only. End-to-end encryption works in every mode (since D2).
  - A Photos folder's devices are phones (Android, iOS), each with a media selection instead of a local path (task 19).
  - A back-end that holds folders cannot be deleted.
- **Transport Backup repositories** are created at folder creation with a random server key, kept protected
  in `Folder.ProtectedRepositoryKey`, and a recovery key shown to the person once (see "Recovery of Transport
  folders"). Devices fetch the server key from `GET .../repository-key`. Given the recovery key, creating the
  folder takes over a repository that is already in the directory instead.
- **End-to-end folders** (any mode) are created by the first device with `async-cli init-encryption`, using
  a passphrase plus a printed recovery key. The device then calls `POST .../repository-ready`. Other devices
  run `unlock`. Unlocked keys are kept on each device so runs go unattended.
- **Leases** (`FolderLeaseService`, in memory, 2 minutes, renewed every 45 seconds) give one device at a time
  the right to reconcile a Mirror or TwoWay folder.
- **Live events:** SignalR `/hubs/sync` sends `SyncEvent {seq, name, args}` on the method `event`, only
  through `ISyncNotifier`. Devices join `device:<id>` and people join `user:<id>`. The events are
  `config.changed`, `folder.changed` (folderId, originDeviceId), `folder.status`, `folder.sync` (folderId, ignored run
  conditions; to one device: its owner pressed *Sync now* for it on the Folders page,
  `POST /api/folders/{id}/devices/{deviceId}/sync` with `SyncNowRequest.Ignore`, no body = all ignored; the agent runs the
  folder as a person's request keeping the conditions not ignored, and without the second argument (older servers) none;
  an offline device is woken by push when it can be (the push carries the folder and the ignored conditions, `SyncNowWake`), else 409; a paused or removed one is 409; rate-limited with
  browsing), `folder.cancel` (folderId, to one device: *Stop* on the Folders page, `POST .../devices/{deviceId}/cancel`,
  409 when it is offline; the agent's `CancelRuns`), `device.revoked` (to the
  device being removed), `alerts.changed` (to people, when incidents open, change or close) and `device.status`
  (deviceId, to its owner: it connected, disconnected or reported a new browsing state). Task 26 adds the device-only hub
  method `ReportChangesWaiting(folderId, until?)` (local changes wait for the quiet period until then, or none wait any
  more): kept in memory with the device's connections, forgotten when it goes offline, sent to the owner as `folder.status`.
  `ReportFolderState(folderId, FolderLiveStateDto)` works the same way for what a folder does now: `RunningSince` while a
  sync or backup runs (set as the run starts, cleared as it ends), `Waiting` while its run conditions hold runs back (the
  reason); an empty state forgets it. The agent sends it again after a reconnect. Since task 17 the hub also
  carries the two device-only calls of "Web UI: browsing a device's folders": the device's `ReportBrowse` and the
  server's `browse` client result.

**Mirror and TwoWay** (`FolderSyncer`):
- It compares, file by file, the local file, the remote listing, and both as they were after the last sync
  (`SyncState`, `sync-state.json` in the device's state directory). The local side is a walk of the whole tree, or (task 26)
  only the paths the agent's watcher recorded since the last run: see "Change tracking and full rescans".
  The remote size and LastModified are only
  change tokens. That is why the S3 `Stat` and listing report the same LastModified.
- **TwoWay:**
  - A change on one side is copied to the other.
  - Changes to the same file on both sides keep the remote version under the original name, and the local
    version as `name (conflict <device> <date>).ext`.
  - An edit wins over a deletion.
  - A file that already exists on both sides with the same size and content is adopted without a transfer.
- **Mirror Upload and Download:** one side is made equal to the other.
- **Safety:**
  - Nothing runs when the local folder is missing (an unmounted disk).
  - Nor when a directory in it cannot be read (permission denied): the scan does not skip it as empty
    (`IgnoreInaccessible` is off), which would delete its files on the storage below the mass-deletion threshold.
  - More than half of the known files (and over 10) deleted in one run → `SyncRefusedException`, unless
    `--allow-mass-delete`.
  - Local deletions go to `<folder>/.async/trash`; remote ones to the plain layout's trash and versions.
  - Clean-up runs once a day.
- Only files are synced. Empty directories and symlinks are not.
- **Writes of the state (task 26):** `sync-state.json` is written only when something in it changed (`SyncState.Dirty`: an
  entry set to a different value or removed, the `Location`, `LastCleanUp`); a run that changed nothing writes nothing locally
  (on a large folder the state is several MB, and rewriting it every run was the run's dominant local write: flash wear).
  `LastSync` alone does not make it dirty: nothing reads it, so it stays in memory and is written with the next real change.
  The checkpoint during a run (an interrupted run keeps the bookkeeping of what it transferred) comes after 50 files and at most
  every 30 seconds: every 50 files rewrote the whole growing file 2,000 times in the first sync of 100,000 files.

**Backup** (`BackupJob`): one snapshot per run, with Source = the device id and the device's newest snapshot as
parent. After each run, snapshots are forgotten per the folder's retention.
- **Only changed directories are walked (task 26):** with the agent's recorded changes, directories without a change keep the
  parent's tree unread (`BackupOptions.ChangedPaths`; see "Change tracking and full rescans").
- **No snapshot when nothing changed (task 26):** `BackupOptions.SkipIfUnchanged` (set by `BackupJob`): when the walk ends with
  the parent's root tree id and no unreadable file, `BackupRunner` saves no snapshot and hands back the parent (with this run's
  stats; `BackupRunner.IsUnchanged`), and `BackupJob` runs no forget (`BackupJobResult.Unchanged`). The run is a success ("No
  changes since snapshot …"), reported as usual, so the folder's last run, overdue detection and alerts are unaffected. Retention
  counts from the newest snapshot, not from now (`within`, the hourly/daily buckets), so with no new snapshot it would forget
  nothing new either; a retention policy that was changed is applied at the next snapshot. The snapshot list's newest entry is
  the last time something changed, not the last run (the folder's device row says when it last ran). A run with unreadable
  files still makes a snapshot (its errors are recorded in it), as before. A backup that finds the repository
locked by a prune is not a failed run: the agent retries it after 30 seconds and reports nothing.

**Prune and check** (forgotten snapshots free space; damage is found before a restore):
- **Schedule:** per folder (`PruneIntervalDays`, `CheckIntervalDays`, `CheckReadDataPercent`), edited in the
  folder form. `MaintenanceSchedule.IsDue` (`ASync.Core`): due when it never ran, when the interval has
  passed, or a day after a failed run. The server's clock decides for everyone.
- **Transport folders: the server** (`MaintenanceScheduler` → `FolderMaintenanceService`).
  - Every `Maintenance:PollSeconds` (default 900; first pass a minute after start) it runs what is due, one
    job at a time, prune before check. `Maintenance:Enabled=false` turns it off.
  - It works directly on the back-end, on a connection of its own (`FolderBackendCache.OpenDedicatedAsync`:
    the cached gateway connection is closed after 3 idle minutes), with the folder's server key.
  - A locked repository (a backup, a download, a device's prune) is skipped without a record and tried again
    on the next pass.
  - Anything else that goes wrong, including a repository that cannot be opened, is recorded as a failed run.
- **End-to-end folders: a device**, because the server has no key. After each backup run, `SyncAgent`'s folder
  worker (so `async-cli run`, not a one-off `sync`) asks `POST .../maintenance/claim`.
  - The server answers which of prune and check this device should do now: due, and not claimed by another
    device (`MaintenanceClaims`, in memory, 6 hours). Paused devices and folders that are not set up get none.
  - The device needs the folder unlocked. It runs the job through the gateway and answers
    `POST .../maintenance/report {kind, ok, message, skipped}`. `skipped` (the repository was busy, or the
    agent was stopped) records nothing and frees the claim.
  - The lock files give the safety; claims only avoid pointless duplicate work. After a server restart the
    worst case is one extra run.
- **By hand:** `async-cli prune` and `async-cli check [--read-data <percent>]`, for one Backup folder or all
  of the device's, Transport or end-to-end. They report to the same endpoint, so the result shows on the
  Folders page, and a manual run counts for the schedule. `check` exits with 1 when it finds problems.
- **Results** are stored on the folder (see "Data model") by `FolderService.RecordMaintenanceAsync`, which
  sends `folder.status` to the owner's pages. The folder's `Revision` does not change, so agents don't reload.

**Agent** (`SyncAgent`, run by `AgentRuntime` for `async-cli run` and `async-cli service run`; see "Agent service and
control channel"):
- One worker per folder, triggered by:
  - its interval;
  - local file changes (FileSystemWatcher; TwoWay and Mirror Upload), after the folder's **wait after changes** (task 26: a
    quiet period restarted by every event, at most the cap after the first unsynced event; `ChangeWait`, timers on the agent's
    `Clock`; see "Change tracking and full rescans");
  - `folder.changed` (TwoWay and Mirror Download);
  - `config.changed`, which reloads the folder list.
- A folder busy on another device (a lease, or a repository locked by a prune) is retried after 30 seconds.
- After a run of an end-to-end Backup folder it does the prune or check the server hands it (see "Prune and
  check").
- Results go to `POST .../report`. Runs that changed the storage call `POST .../changed`. Mirror and TwoWay runs read what
  changed on the storage from `GET .../changes` (task 26) instead of listing it, see "Change tracking and full rescans".
- **State for status displays:** `Connection` (Connecting, Connected, Reconnecting, Offline, Revoked) and
  `Folders` (each worker's activity, progress, last result and time, next run), with `StatusChanged` and
  `FolderStatusChanged` events. `RequestRunAsync(folder)` asks a worker for a run that starts after the request and
  returns its result; a worker replaced after a settings change hands its waiting requests to the new one.
- A first hub connection that fails (no network at boot) is retried in the background with backoff up to 5 minutes;
  SignalR's own reconnect only covers connections that once worked.
- **Progress** (`RunProgress`): `FolderSyncer` sets the plan's totals (files to transfer or delete, bytes to
  transfer) and counts each file and the bytes of the current one (download buffers, upload parts); `BackupJob`
  reports through its `IProgress<BackupProgress>` (no totals: a backup does not count its folder first). The
  syncer only writes plain fields (`Volatile`/`Interlocked`, no locks, events or allocations per update), and
  readers take snapshots: the control channel twice a second while somebody subscribes. Without a progress object
  the download path is the old `CopyToAsync`.
  A run also names its **step** (`RunProgress.Step`, with a `Detail` that updates): starting, the folder's lease,
  checking N changed local paths or scanning the local folder (why in full; a live file count), reading the
  storage's change log, looking at N remote changes or listing the storage (why in full; a live entry count),
  comparing the two sides, applying N changes (the detail is the current file's verb: uploading, downloading, …),
  cleaning up versions and trash, reporting to the server; a backup: opening the repository, reading the
  snapshots, backing up, the retention policy. Steps are few per run, not one per file: each one's start and
  duration go to the agent's log at Information (`"Docs": Listing the storage (no sync state yet) (3,000 files)
  took 41.2 s`), and the snapshot carries `step` (`"<step>: <detail>"`) to the apps and `async-cli`.

**Device identity on the CLI** (`FileClientStore`): stored in `ASYNC_CONFIG_DIR`, or by default
`~/.config/async`, as files only the user can read:
- `identity.json`: the server, device id and P-256 private key;
- `token.json`: the current 15-minute access token (`ITokenCache`), so one-command processes don't sign in
  every time;
- `keys/<folder>.key`: unlocked end-to-end keys;
- `state/<folder>/`: sync state;
- `agent.lock`, `agent.endpoint`: see "Agent service and control channel".

**Secrets per platform** (`ISecretProtector` in `ASync.Client.Core/Secrets`, behind the same `IClientStore`): the
private key in `identity.json` and the folder keys in `keys/` are written as
- plain base64 (`file`): Linux and Docker. The 0600 file is the protection, as before. libsecret was left out: it
  needs a D-Bus session with an unlocked keyring, which a lingering user service, a system unit, an SSH session or a
  container does not have, and binding it means a native library; a keyring would add little against a process
  running as the same user, which can read either.
- `dpapi:<base64>`: Windows, DPAPI with CurrentUser scope (`System.Security.Cryptography.ProtectedData`); only the
  same Windows account can decrypt it, also from a copied file.
- `keychain:<account>`: macOS, a generic password in the login Keychain (service `ua.pp.chds.async`, account
  `<hash of the store's path>/<id>`); the file only names it. Bound with `LibraryImport` to Security.framework's
  `SecKeychain*GenericPassword` functions: deprecated by Apple but shipped, and simple enough to bind without
  Objective-C, a NuGet binding or a native build step.
- `SecretProtectors.Unprotect` reads every format, so stores made by older versions (all plain) keep working, and
  `FileClientStore` rewrites a secret in this machine's format when it reads one in another (`TryMigrate`: a
  read-only mount or a locked Keychain leaves the old file as it is). A `dpapi:` or `keychain:` value elsewhere fails
  with a message naming where it can be read. `ASYNC_SECRET_STORE=file` chooses the file on every OS (a Mac without
  a login Keychain, e.g. a LaunchDaemon). The Keychain and DPAPI paths are only compiled on Linux; CI runs the DPAPI
  round trip on Windows.

### Change tracking and full rescans (task 26)

A run on a large folder costs a walk of the local tree, a listing of the storage and the state's bookkeeping. This section is
what decides when runs happen and how much of that they do.

**What triggers what.** Only local file events wait; everything else runs at once, as before:

| Trigger | TwoWay | Mirror Upload | Mirror Download | Backup |
|---|---|---|---|---|
| Local file event (watcher) | after the wait | after the wait | — | — |
| Interval (`RunOnInterval`), WorkManager / BGTask | at once | at once | at once | at once |
| `folder.changed`, reconnect | at once | — | at once | — |
| *Sync now*, `async-cli sync`, requests | at once | at once | at once | at once |
| Settings change (a new worker) | at once | at once | at once | at once |

**The wait after local changes** (`Folder.ChangeDelaySeconds` = quiet period, `ChangeMaxDelaySeconds` = cap; `ChangeWait` in
`ASync.Client.Core/Sync`): each watcher event restarts the quiet period; the run is due at `min(last event + quiet, first event +
cap)`, so a burst of saves is one run, and a folder whose files are saved without pause still runs every cap. A run, whatever
started it, takes what waited (`TakeChanges`: the timer is cleared). The defaults (5 s, 10 min) are the old fixed 5-second debounce
plus a cap; the old debounce had none, so a file written every few seconds (a log) never let the watcher's run start and only the
interval synced it. The forms offer presets (Immediately = 5 s, 1, 5, 15, 30 min) with the cap derived from them
(`ChangeDelayDefaults.CapFor`: four times the quiet period, at least 10 minutes, at most a day): one choice for people, two
numbers for the API. The quiet period is at most a day.

**Files still changing** (the per-file settle time with the same cap): an automatic run (any trigger but a person's) of a
TwoWay or Mirror folder holds back files modified within `max(SyncOptions.SettleTime, quiet period)` (Android keeps its 10 s
minimum), so a run the interval or another device started does not upload a file in the middle of a burst. Each held-back path's
"first seen changing" is kept by the worker across runs (`SettleRules.FirstSeen`, in memory; after a restart the next run counts
afresh), and the first watcher event the run waited for counts as the earliest sighting (`ChangedSince`): a path held back for
the cap goes anyway, still changing, and counts afresh from then. The run's `SyncResult.SettlesAt` (the earliest a held-back path
may go: settled, or capped) sets when the worker runs again. A person's run (*Sync now*) holds back only for the platform's
`SettleTime` (Android's 10 s, nothing elsewhere), as before: it takes every file as it is now. Backups are never held back.

**Incremental local scans** (`LocalWatcher` + `LocalChangeSet` in `ASync.Client.Core/Sync`, `FolderSyncer.ScanChanged`):
- **What is recorded:** every folder on a watchable tree (a directory on disk; `FolderKind.Files`, any mode, Backup and Mirror
  Download included) has a watcher that records relative paths: written, deleted and a rename's old name as *paths* (look at
  them), created and a rename's new name as *subtrees* (a directory that appeared is walked whole: what was in it arrived without
  events of its own). `.async/` is ignored; an excluded or `.async-tmp` path records the directory holding it instead (its
  content is not synced, but its coming and going changed that directory's time, which a backup records). Only TwoWay and Mirror
  Upload folders also *run* on events.
- **A run** takes the set (`Take`) and starts a new one, so events during the run belong to the next. With a trustworthy set,
  `ScanChanged` stats only those paths: a file is stat'ed; a directory is listed (files in it stat'ed, subdirectories nobody knows
  walked whole); a path that is gone takes every known path under it with it. Every other path the sync state knows is taken as
  the state recorded it (unchanged, since nothing was recorded). The result feeds the same `Decide`; the remote side is still a
  full listing (until "Remote changes" below). `ScanLocal` stays for full scans.
- **Full scans happen** (the reason is in the run's log line: `"Docs": 3 up, 0 down, 0 deleted. [full scan (the change watcher
  overflowed)]`, or `[12 changed paths]`) when: there is no watcher (Android's document trees and shared storage, iOS, photo
  libraries, address books and calendars); it is the first run since the agent (or the folder's worker, after a settings change)
  started; the watcher overflowed (`InternalBufferOverflowException`) or failed; the sync state is missing or was made at another
  location (`SyncState.Location`); more than `LocalChangeSet.Limit` (20,000) paths changed between two runs (stat'ing that many one
  by one costs about a walk, and it is usually a tree being copied in); the root itself was replaced; the full-rescan schedule
  (below) is due.
- **Handing on:** a run that went through hands what it could not finish back to the set (`SyncResult.Retry`: files still
  settling, failed transfers, paths it could not look at, uploads refused by the quota); a run that did not get through (skipped,
  stopped, refused, failed) gives back everything it took (`Restore`).
- **Safety, unchanged:** the missing-folder refusal and the mass-deletion check work on the merged result as before; a directory
  that cannot be listed refuses the run as in a full scan. **A path that cannot be looked at is never taken as deleted:** .NET's
  stat says "not there" also when it is not allowed to look, so a missing path counts as gone only when a listing of its parent
  confirms it (`ConfirmedAbsent`, up to the folder itself); otherwise it is an error for that path, nothing is done to it (or under
  it, on either side), and it is looked at again next run.
- **Linux:** inotify needs one watch per directory (`fs.inotify.max_user_watches`, often 8,192 or 65,536 per user). A watcher that
  cannot be created, or fails later (out of watches), marks the set broken: the folder is scanned in full on every run (with its
  interval, as before task 26), and the log says so once ("… raise fs.inotify.max_user_watches").
- **Backup** (`BackupOptions.ChangedPaths`, set by `BackupJob.Changes`): a directory with no recorded path in or under it keeps
  the parent snapshot's tree id for it without being listed; the per-directory tree blobs make that the tree a full walk would
  build (the root is always listed). This changes `BackupRunner`'s inputs only, not the repository format. The changes count from
  the snapshot the worker's previous run ended with (`LocalChanges.BaseSnapshot`): they are used only when that is still the
  device's newest snapshot (one forgotten or made elsewhere meanwhile means a full walk), and a run with unreadable files makes the
  next one full (they are not in the set any more). Stats of a reused directory are not counted ("N unchanged" counts only what was
  looked at).

**Remote changes from the server's change log** (`FolderChangeLog`, `FolderChange`, `GET /api/sync/folders/{id}/changes`;
client `GatewayChangeFeed`, `FolderSyncer.ScanRemoteChangedAsync`):
- **What is logged:** the storage gateway appends every path it writes, deletes or moves for a Mirror or TwoWay folder: a device's
  `PUT file`, `DELETE file`, `move` (both names), a completed part upload (its path), and the web UI's restores (device id null).
  Everything devices write goes through the gateway, so their syncs, the Android documents provider and the iOS File Provider are
  all in it without the devices reporting anything; `POST .../changed` stays the "wake the others" signal it was. The folder's
  `.async/` is not logged (a move from `.async/incoming` into place logs the place; versions and trash moves log the file).
  Backup folders have no log. Each entry has a sequence (`FolderChange.Id`, growing over all folders, hence within each), the
  path, the device and the time. The paths are the storage's: an encrypted open-layout folder's (Transport, EndToEnd) are its
  stored names, which the device turns back into plaintext (`EncryptedTreeBackend.ToPlainAsync`; a name it cannot decrypt is
  not its own and is skipped).
- **Reading it:** `GET .../changes?since=N&limit=M` (devices only, members only; at most 1,000 per page) answers
  `FolderChangesDto {next, cursor, complete, trimmed, changes}`; without `since`, only where the log is. Sequences are handed out at
  insert and committed a moment later, so concurrent writes can become visible out of order: the `cursor` a device keeps stays
  behind entries younger than 10 s (`FolderChangeLog.Settle`), which it reads again next time, so one that committed late is never
  skipped. A cursor older than the trimmed part, or newer than the log (a restored database), answers `trimmed`.
- **Kept:** 30 days and at most 100,000 entries per folder, trimmed hourly by `CleanupScheduler` in one SQL statement that also sets
  `Folder.ChangesTrimmedThrough` (the highest sequence removed).
- **The device** keeps its cursor in `SyncState.RemoteCursor` (with the excludes it was taken under, `RemoteExcludes`). A run with a
  usable cursor takes every path the state knows as the storage had it after the last sync and stats only the logged paths (a
  directory that was moved as a whole is listed; a missing path takes what was under it), plus `SyncState.RemoteRetry`: what the
  previous run could not finish (still settling, failed), whose remote side is looked at again whatever the log says (else a
  remote change to a file that was busy here would be lost). It lists in full when: no cursor (a new device, a new state), the log
  was trimmed past it, the excludes changed, more than 5,000 paths changed (`GatewayChangeFeed.Limit`), the full-rescan schedule
  is due, or the server has no log or cannot answer. The cursor kept is where the log was **before** the run looked, so the run's
  own uploads are read once more next time (a stat each). When only the cursor moved, it is written to `sync-state.json.cursor` (a
  few bytes) rather than the whole state; the next full save folds it in. The run's log line says how: `[3 changed paths; 0 remote
  changes]`, `[full scan (…); full listing (…)]`.
- **Not seen without a full listing:** writes made straight to the storage, outside ASync (another WebDAV client, `aws s3 cp`,
  editing the server's directory): the full-rescan schedule (twice a day by default) and every run without a cursor pick them up.

**The full-rescan schedule** (`Folder.FullRescanHours`, default 12, 1 h–30 days; `FullRescanSchedule`): a folder that follows
recorded changes is still walked in full (and, with the change feed, its storage listed in full) every `FullRescanHours` after the
last full scan that went through, with a spread of ±20 % so devices and folders that started together do not all walk at once.
Why 12 h: the cases change tracking cannot see are rare and bounded (a change while the watcher was broken without noticing, a
write straight to the storage outside ASync), changes while the agent was stopped are caught by the first run after a start
anyway, and a full walk of 100,000 files costs seconds on a computer: twice a day is no wear, and a missed change shows within
half a day. The schedule lives in the worker (in memory): the first full scan after a start sets it.
- **Phones:** `SyncAgent.FullRescanConditions` (Android and iOS: Wi-Fi and the charger, `UnmeteredOnly` + `ChargingOnly`, on top
  of the folder's own run conditions): a due full rescan waits until they hold, and runs stay incremental until then (logged once
  per due rescan). There is no separate background job for it: on Android, WorkManager's periodic job for the folder runs with the
  folder's own constraints, and the first of its runs that finds Wi-Fi and the charger after the rescan is due does the full scan
  (typically at night); on iOS, the `BGProcessingTask` (minutes, usually at night on the charger) is where it happens, while the
  short `BGAppRefreshTask` runs stay incremental. What a platform cannot see never blocks ("Run conditions").
- **Where nothing is watched** (Android's document trees and shared storage without All files access, iOS's folders, photo
  libraries, contacts and calendars), every run is a full local scan, as before; the remote change feed (below) still saves the
  storage listing.

**Next steps (not in task 26):**
- **Resumable platform journals**, so the first run after a start need not be full: the Windows USN change journal (a journal id
  and the last USN per volume, kept in the state: changes while the agent was stopped are read from the journal), macOS FSEvents
  event ids (`kFSEventStreamCreateFlagFileEvents` with `sinceWhen` = the last event id), Android MediaStore's generation
  (`MediaStore.getGeneration`, for shared storage without a watcher). Linux has no persistent journal (fanotify does not replay).
- **The sync state as a journal:** `sync-state.json` is still rewritten whole when anything changed (11 MB for 100,000 files):
  an append-only journal of changed entries, compacted now and then, or SQLite, would make a run that changed 10 files write
  kilobytes.

**Status.** While changes wait, `FolderState.ChangesWaitingUntil` (control channel `FolderInfo.ChangesWaitingUntil`) says when
they run: the apps show the pill *Changes waiting* and "Changes waiting: syncs in 25 min". Folders with a quiet period of 30 s or
more also tell the server (`ReportChangesWaiting` over the hub, when the wait starts, moves by more than 30 s, or ends), so the
web UI's device row shows it; the default 5-second wait is never reported (it would only flicker).

### Large files (resumable transfers)

Measured before this was built (v0.1.4, Local back-end, server in Docker): a 1 GB TwoWay upload took 14 s and
the gateway held all of it in a temp file on the server; killing the agent half-way and syncing again sent the
whole gigabyte again (94 s, the server's temp file growing from zero). S3 moves used `CopyObject`, which S3
refuses over 5 GB; SFTP and SMB reads copied the file to the server's disk before sending the first byte.
The same measurement afterwards: the server's temp disk stays empty (1 MiB) and, after a kill with 640 MB
stored, the next sync sends only the missing 384 MB (11 s). An uninterrupted 1 GB upload takes longer than
before (27 s against 14 s on that machine): parts go one after the other, and each is hashed on both sides and
flushed to disk before it is acknowledged. Sending the next part while the server stores the previous one
would win most of that back.

Gap item 7 pipelines the parts (3 in flight, see below). Measured on the same machine afterwards, 1 GB TwoWay
uploads to a Local back-end with the server in Docker, alternating builds on stacks running side by side (the host
disk was 95% full and runs vary a lot, so medians): the sequential parts of v0.1.4 before this change 17.3 s (11.5–45.2
over 6 runs; two runs stalled over 40 s), pipelined 12.8 s (8.8–18.3 over 6 runs, no stall); the single PUT from
before resumable uploads 36 s (17.6–57.4 over 4 runs) against 18.2 s pipelined in the same session (16.6–85.6, one
stall). On this host the server's disk (one flush per part) is the limit, so pipelining wins less than on a link with
real latency, where it hides the round trip of every part.

**Uploads in parts** (`UploadService`, `FolderStorageController`, `RemoteStorageBackend.WritePartsAsync`):
- `POST storage/uploads {path, size, mtime}` starts an upload, or returns the device's unfinished one with the
  same path, size and mtime (one `UploadSession` per device and path; anything else replaces it, aborting the
  old one). The answer is `{id, partSize, partCount, receivedParts}`.
- `PUT storage/uploads/{id}/parts/{n}`: exactly that part (`Uploads__PartSizeMB`, 16 by default, 5–64; the last
  is shorter), with `X-Content-SHA256`. The server reads the part into memory (at most `Uploads__MaxParallelParts`
  = 4 parts at once, so 64 MB; nothing is written to the server's disk), checks its length and hash, writes it
  to the back-end (`IPartUploadBackend.WritePartAsync`) and only then records it. A part that fails is sent
  again (three tries); a part sent twice replaces the first.
- **The client keeps up to 3 parts in flight** (`RemoteStorageBackend.MaxPartsInFlight`, gap item 7): parts are read
  from the file in order, one buffer per part in flight (48 MB on the device), and the next one travels while the
  server hashes, stores and flushes the previous. Each part is acknowledged on its own, so resuming is unchanged; when
  a part fails for good no new part starts, the ones in flight finish (each stored part is one less next time) and
  the failure is reported. The server's bound is unchanged: `Uploads__MaxParallelParts` (4) parts in memory at once
  over all uploads; parts beyond that wait for a slot. Concurrent parts of one upload are safe on every back-end
  (offset writes into one staging file opened for shared writing, S3 multipart, staged part files) and in the database
  (each part is its own row).
- `POST storage/uploads/{id}/complete`: with every part recorded, `CompletePartsAsync` puts the file in place at
  once (rename, or S3 CompleteMultipartUpload) and the session is deleted. `DELETE storage/uploads/{id}` abandons.
- A session whose back-end was changed meanwhile, or that the back-end no longer knows, answers "gone"; the
  client then starts once more from zero.
- **Resuming needs no state on the device.** `FolderSyncer` names the upload in `.async/incoming/` after the file
  (`PlainStore.PutAsync(…, uploadKey)` = SHA-256 of path, size and mtime), so the next run after an interruption
  (a lost connection, a killed agent, a restart of either side) writes the same incoming path with the same size
  and mtime, gets the same session back and sends only the parts not in `receivedParts`. The incoming → place
  move is unchanged, so the commit stays atomic. The run's message says how much was continued
  (`continued 1 upload(s): N bytes were already on the server, M sent`); `async-cli sync --progress` prints a line
  per stored part.
- **Clean-up:** `CleanupScheduler` (hourly) aborts sessions without a new part for `Uploads__AbandonAfterHours`
  (24) on the back-end (staging file removed, S3 upload aborted) and deletes them; deleting the folder or device
  deletes them with it, and a purge also aborts every S3 multipart upload under the folder's root.
  `PlainStore.CleanUpAsync` keeps removing abandoned `.async/incoming` files and, when run on a back-end itself,
  S3 multipart uploads older than a day (`AbortStalePartsAsync`).
- Repositories are unchanged: packs (16 MB) are below the threshold and keep using one PUT.

**Downloads** (`FolderSyncer.DownloadAsync`): the file is fetched into `.async/tmp/<key>.part`, named after the
remote version (path, size, LastModified), with ranged reads. A download that breaks off is continued from the
partial file's length, up to three times within the run and otherwise in the next run (also after a restart);
the run's message says `continued download(s): N bytes were already here`. A partial file of a version that is
gone is deleted after a day. Only a complete, size-checked file is moved into place.

**Back-ends:** S3 multipart upload for parts and for large writes, multipart copy for moves over 5 GiB; Local,
SFTP, SMB offset writes into a hidden staging file; WebDAV staged part files joined at the end (Nextcloud's own
chunked-upload API is not used). See "Storage back-ends".

**Tests:** `UploadTests` (the real controller and service behind a fake HTTP handler that breaks off after N parts:
only the missing parts are sent the second time; changed files start over; damaged and wrong-sized parts are
refused; idle sessions are aborted on the back-end; a forgotten session starts once more; parts go up to three at a
time, and a pipelined upload that breaks off keeps every part that arrived; the quota cases of "Storage usage,
quotas and health"), `DownloadResumeTests`,
the conformance cases, and `scripts/e2e-sync.cs` (a TwoWay file of `ASYNC_E2E_LARGE_MB`, default 200, whose
upload and download are each killed part-way and continued, ending byte-identical).

**Known limits:** WebDAV completes by reading the parts back and writing the file once more, inside the
`complete` request, and an S3 move over 5 GiB copies on the S3 side inside the `move` request: both take a while
for very large files, so a reverse proxy in front of the server needs a generous read timeout. A partial download
is trusted by its length: after a power cut (not a killed process) its last bytes could be wrong, and such a file
fails no check until it is opened. Parallel files are not uploaded at once (one file at a time, up to 3 parts of it).

## Deleting folders and users

Gap item 4. Code: `Services/PurgeService.cs`, `Services/AccountDeletionService.cs`, `HostedServices/PurgeWorker.cs`,
`Engine/Storage/StorageTree.cs`, `Core/Security/AccountRules.cs`.

**Folders** (`DELETE /api/folders/{id}`, owner only; 404 for anyone else, 403 for device tokens):
- Without options, as before: the row goes (with its memberships and alert incidents), devices get
  `config.changed`, and the data on storage and devices stays (204). The UI says so and, for a Transport Backup
  folder, that its recovery key is then the only way to open the data (or that there is none yet).
- `?purge=true&confirm=<folder name>` also deletes the stored data (202 with a `PurgeJobDto`; the UI asks for
  the name to be typed):
  1. Refused up-front (409, nothing changed) while a device holds the folder's lease (Mirror/TwoWay) or the
     repository has a live lock (Backup: a lock file under `locks/` modified less than 30 minutes ago, judged by
     the storage's modification time, so encrypted lock files need no key), and when another folder's data
     overlaps the root (below). Refusing is simpler to understand than waiting: the person tries again.
  2. The job is saved in the same transaction that deletes the folder row, so there is never a deleted folder
     whose purge was lost, nor a purge of a folder that still exists. Devices lose access with the row.
  3. `PurgeWorker` (a hosted service, woken by `PurgeSignal`, otherwise every 30 seconds) runs jobs one at a
     time. Before deleting anything it checks again for overlap and for a lease or live lock: while busy the job
     is `Waiting` (retried every 30 seconds, failed after 45 minutes).
  4. `StorageTree.DeleteAsync` lists the root recursively on the back-end opened for the owner (inside
     their own directory, `Folder.StorageArea`, on a shared back-end) and deletes each file **only if its path lies strictly inside the root**
     (`root/…`; a sibling such as `root-old` is not inside, whatever the listing returns), then removes the
     emptied directories deepest first. It refuses an empty root (the whole storage). Two passes, so files
     written meanwhile are caught; what is still there is reported as `FilesLeft`.
  5. Progress (files and bytes) is written every 2 seconds through a separate database scope; the result
     (`Done`, or `Failed` with a message) is stored and sent as `purge.changed` to the requester. A restart
     mid-way leaves the job `Running`; the worker resumes it (deleting is idempotent, counts add up).
     Only the storage's errors make a job `Failed`. A database that does not answer (it often shares the busy disk)
     leaves the job as last saved, to be tried again, and a progress write that fails is only logged
     (`ProgressReporter`, shared with conversions).
- **Why a background job:** a large repository on S3 or SFTP can take many minutes. An HTTP request would time
  out in a proxy and leave the person not knowing what happened; the job has a status the Folders and Users pages show
  (`GET /api/purges`, reloaded on `purge.changed`, which is also sent when a job is queued and on each progress write: the requester's jobs, finished ones for a week; deleting a folder answers 202 with its job) and survives
  restarts.
- **Roots never overlap — checked physically.** Folder roots on one back-end row never overlap (creation rule),
  but two back-end rows can point at the same place (two Local back-ends `/data` and `/data/a`, two S3 entries
  for one bucket). `PurgeService.Location` turns settings + user area + root into a scope (local disk, S3
  endpoint + bucket, WebDAV origin, SFTP host:port (+ user for relative paths), SMB host + share) and a path;
  any other folder whose location contains or lies inside the purged one refuses the purge. Best effort by the
  settings as typed (two host names for one server look different). Unreadable settings are skipped.
- **No new folder on a root being purged:** `FolderService.CreateAsync` refuses a root that overlaps an
  unfinished job on the same back-end (and, on a shared one, the same user).

**Users** (`DELETE /api/users/{id}[?purge=true&confirm=<username>]`, admins only; `GET /api/users/{id}/deletion`
lists what goes, for the confirmation):
- `AccountRules.CanDelete`: not yourself, not the last admin (the UI hides the button for both).
- The user's active devices are revoked first through the same path as removing one device (`RevokedAt`,
  `device.revoked`, `DeviceConnections.Abort`), so running agents stop at once; the rows then go with the
  account.
- One transaction (`UserRepository.DeleteAsync`): the purge jobs are added, then the user's folders (cascading
  memberships and incidents), their personal back-ends (with credentials), then the user (cascading devices,
  enrollment codes, refresh tokens, alert channels, settings and incidents). Folders go first because they
  restrict deleting the back-ends they use. Shared back-ends stay.
- Stored data stays by default. With `purge`, one job per folder, as above but requested by the admin (who sees
  them on the Users page). They work after the personal back-ends are gone (each job has its own copy of the
  protected settings) and wait — rather than being refused — for the revoked devices' leases (2 minutes) and
  locks (30 minutes) to run out. Overlap with a folder outside the account refuses the whole deletion (400).

## Storage usage, quotas and health

Gap item 7. Code: `Services/UsageService.cs` (+ `UsageOptions`, `UsageScanSignal`), `HostedServices/UsageScanner.cs`,
`Services/StorageHealthService.cs` (+ `HealthOptions`), `HostedServices/StorageHealthScheduler.cs`,
`Core/Alerts/QuotaRules.cs`, `Infrastructure/Repositories/UsageRepository.cs`, `Controllers/UsageController.cs`.

**Counting usage** (never on a page load: listing a large folder on S3 or SFTP takes a while):
- `UsageScanner` lists every folder's root on its back-end (`FolderBackendCache.OpenDedicatedAsync`, one folder at a
  time) every `Usage__ScanIntervalHours` (6; the first pass `Usage__FirstScanSeconds` = 120 after start), and at once
  when asked (`POST /api/usage/scan`: the person's folders; `?all=true` for admins: everyone's). Owners' pages get
  `usage.changed` afterwards. `Usage__Enabled=false` turns scans off (usage then only grows with uploads).
- Per folder it stores the total size and file count; for plain folders also the part under `.async/` (versions,
  trash, unfinished uploads); for standard-encryption Backup folders also the deduplicated content (`Repository.StatsAsync`:
  every distinct blob once, before compression, from the index files only, no pack is read) and the snapshot count.
  End-to-end repositories cannot be read by the server: only their size on storage is known. A failed scan keeps the
  previous counts and records the error.
- **Between scans** every upload the gateway accepts is added to the folder's `PendingBytes` with one SQL upsert
  (`AddPendingAsync`), so parallel uploads never lose counts: a plain PUT after it succeeded, a part upload when it
  *starts* (its whole size; a resumed upload is neither checked nor counted again). A scan subtracts what was pending
  when it started (it saw those files) and keeps what arrived while it ran.
- **Accuracy:** usage = last scan + uploads since, so it errs on the high side and never on the low: deletions,
  overwrites (the old version moves to `.async/versions` anyway) and abandoned part uploads count only from the next
  scan, and an overwrite is counted twice until then. Writes that bypass the gateway (the server's own prunes and
  checks, web-UI restores and trash emptying) are only seen by the next scan. A quota can therefore be overrun at most
  by the uploads in flight at the moment it fills, never by more.
- Totals: per person = the sum of their folders; per back-end = the folders on it (the caller's, and everyone's for
  admins). They are summed when asked (`UsageRow`s), not stored.

**Quotas** (`UsageService.CheckUploadAsync`, called by `FolderStorageController.Write` and `UploadService.StartAsync`):
- `AppUser.QuotaBytes` (all their folders) and, on a shared back-end, `StorageBackend.UserQuotaBytes` (each user's
  share of it; one user filling a shared disk cannot lock the others out). Set by admins: `PUT /api/users/{id}/quota`,
  `PUT /api/storage-backends/{id}/quota` (shared only) with `{quotaBytes}` (null = none).
- An upload that would take usage past either limit is refused with 507 + `X-Storage-Error: quota` and a message
  saying how much is used. Devices map it to `StorageQuotaExceededException`: the run fails with that message (so
  the device's Failing alert follows the usual rules), and `FolderSyncer` stops trying further uploads in that run
  (`N file(s) not uploaded: over the storage quota.`) while downloads and deletions go on.
- Never refused: reads, deletes, moves, restores (web UI and device), and in Backup folders everything but packs
  (`data/`: snapshots, indexes, locks and keys are small, and refusing them would stop forget and prune, the way back
  under). A device holding the folder's prune claim (`MaintenanceClaims.Holds`) may also write packs, because a prune
  repacks before it deletes; `async-cli prune` by hand claims too (`POST maintenance/claim?manual=Prune`).
  Transport folders are pruned by the server directly on the back-end, outside the gateway.
- `QuotaRules` (pure): states Ok / Warning (from `Quotas__WarnPercent`, 90) / Over; what a write may add; which paths
  count. Alerts: QuotaWarning and OverQuota (see "Overdue detection and alerts").
- **Known gap:** a modified agent could claim a prune to write packs past its quota. Quotas guard against accidents
  and fair sharing, not against a person's own hostile device.

**Health checks** (`StorageHealthService`, run by `StorageHealthScheduler` every minute or `Health__RetryMinutes` if
shorter; the first pass 30 s after start):
- Each back-end's connection test (the Storage page's "Test": write, read, list, rename, delete under `.async-check/`)
  runs every `Health__IntervalMinutes` (60), and `Health__RetryMinutes` (5) after a failure, so a blip is over before
  anyone is told and a real outage is reported within minutes. A test that does not answer within
  `Health__TimeoutSeconds` (60) fails. Results go to `LastCheckedAt`/`LastCheckOk`/`LastCheckError`/`CheckFailures`.
- After `Health__FailuresBeforeAlert` (2) failures in a row the owner gets a StorageFailing incident (admins for
  shared back-ends); the next working test resolves it. `Health__Enabled=false` turns the checks off.

**API:** `GET /api/usage` (people: totals, per back-end, per folder, last and next scan), `POST /api/usage/scan`;
`GET /api/folders` carries each folder's `usage`; `GET /api/storage-backends` carries `usedBytes` (the caller's),
`totalUsedBytes` (admins), `userQuotaBytes` and `checkFailures`; `GET /api/users` carries each person's `quota`
(`QuotaStatusDto`: used, quota, state from `Quotas__WarnPercent`).

**Web UI:** a "Storage used" card (total against the quota with a meter, each shared back-end's limit, when it was
counted, "Count again", which for admins counts everyone's) on the Storage page only; each folder's size on its card
(with versions and trash, or the deduplicated data and snapshots); each back-end's use as one line and its health as a
pill (relative time and error in the tooltip); a Storage column and a Quota button on the Users page, and *⋯ → Quota…*
on shared back-ends for admins.

## Server log (the Log and Server log pages)

`ServerLogProvider`, an `ILoggerProvider` in the DI container, copies every line the server's loggers let through (after
their level filters) into `ServerLog`: a ring of the last 5,000 lines in memory, the server's counterpart of the agent's
`ActivityLog`. Nothing is stored; the container's log is the full history.
- **What a line is about** comes from its message arguments: name them exactly `{FolderId}`, `{DeviceId}` and `{UserId}`,
  written after the words folder, device and user ("Device {DeviceId} finished syncing folder {FolderId}: …"). The source
  is then the folder, else the device, else the area (`AreaOf`: the logger's class in words). The container's log keeps
  the ids; `ServerLogService` puts names in their place when the page asks (names cached for a minute).
- **`GET /api/log`** (`before`, `after`, `minLevel`, `source`, `text`, `limit`), admins only: lines cover every account. Each
  line and source carries its owner; folders and devices are labelled `user/name`, `user:N` is a source (everything of one
  person), a folder or device filter matches every line about it, and the text filter also matches `user/device`.
- **`GET /api/log/mine`** (`Roles.Users`), same parameters: only lines about the caller, their folders and their devices. It
  leaves out `LogEvents.Internal` lines (upload sessions by id and temporary path), exception details, and any other
  account's lines, and masks whatever `.async/incoming/…` path is left. So log a line that only an admin can make sense of
  with `LogEvents.Internal`, and give people a line of their own.
- **Uploads by their real path:** a large file is uploaded to `.async/incoming/…` and then moved into place, so its path is
  known to the server only at the move: `UploadService.MovedAsync` logs it then (decrypted when the server has the folder's
  key; without a name for end-to-end encrypted folders).
  The answer carries the sources in memory (`folder:12`, `device:…`, `server:Usage`), the capacity and `startedAt`.
- **The pages** (`pages/Log.tsx`: `/log` with `mine`, and `/admin/log`) load the newest 300 and ask for newer ones every 2 seconds while
  visible and not paused. They start over when `startedAt` changed (a restart numbers lines from 1 again) or more than a
  page is new.
- `appsettings.json` keeps `System.Net.Http.HttpClient` at Warning: its Information lines print request URLs, and webhook
  and push addresses are secrets.
- **Never log secrets or codes**, nor the name typed at a failed sign-in (it may be a password).

## Device status and sync attempts

The Devices page shows each device's network and battery, and the owner's log has a line for every attempt to sync, also the
ones that did not start. Devices send both only with something they do anyway (a run, a run that did not start, a wake-up):
never on a timer, so a phone spends no battery or background time on it.
- **Conditions:** `DeviceConditions` (the run conditions' probe) also carries `BatteryPercent` and `Network` (`NetworkKind`:
  iOS from `NWPath.UsesInterfaceType`, Android from `NetworkCapabilities` transports, desktops leave it Unknown and give the
  charge from sysfs, `pmset` or `GetSystemPowerStatus`). `AttemptReporter.ToStatus` turns it into `DeviceStatusDto`.
- **Finished runs** go with their report as before (`POST /api/sync/folders/{id}/report`, which logs "finished syncing" /
  "could not sync"); `SyncReportRequest` now also carries `Trigger` (what started the run) and `Status`, both appended to that
  line ("… (started by: push test; Wi-Fi, charging, 82 %)").
- **Runs that did not go through** (`RunAttemptOutcome` Waiting: the folder's conditions; Skipped: another device holds it, the
  repository is busy; Stopped: cancelled, e.g. iOS ending background time) and **wake-ups** (Woken: a push, an iOS background
  slot, with what came of it) go to `POST /api/sync/attempts` (`RunAttemptsRequest`, `Roles.Device`) through the agent's
  `AttemptReporter`: one line each in the server log under the device and the folder, so `GET /api/log/mine` shows them. The
  folder worker sends a Waiting attempt only when the reason changed or something asked for the run (not on every look at
  the conditions), and a repeated Skipped only when asked. What cannot be sent (offline) waits in memory (at most 50,
  newest kept) and goes with the next one, with its own time (`At`, shown as "sent later"); a refusal (older server) is dropped.
- **Triggers:** `FolderWorker.Trigger(reason)` keeps the first reason since the last run (`_trigger`); a run that the
  interval started says "interval". `RequestRunAsync`/`RunAutomaticAsync` take a `reason` ("push test", "background refresh",
  "background (interval)").
- **Status on the device row:** `Device.StatusJson` (the newest `DeviceStatusDto`, stamped `ReportedAt` by the server), written
  by `DeviceActivityService` when it changed (network, charger, low, battery by 5 %) or is 10 minutes old, then
  `device.status` to the owner. `DeviceDto.Status`; the Devices page's "Network and battery" column and the Details dialog,
  which links to `/log?source=device:<id>`.
- **A wake-up's line has no details:** which folders synced, stopped or waited and how long it took (`IosWords.Runs`); each run has its own line.
- **iPhone wake-ups:** a "test" push (Send wake-up) also opens the live connection (as "browse" does), so the Devices page shows
  the iPhone online while iOS lets it run. The wake line is sent before the completion handler is called (up to 5 s), since
  iOS suspends the app after that.
- **Successful wake-ups** are logged at Information ("Wake-up sent to device … accepted"), so the log tells a wake the server
  sent from one the device then reported.

## Web UI style

The UI belongs to the owner's app family (abook, nopds, …): same layout and components, its own palette.
- **Shell:** `layouts/AppLayout.tsx` + `components/Sidebar.tsx`, after abook's sidebar. Top: ☰ toggle, app name,
  version pill (`__APP_VERSION__`, `components/VersionPill.tsx`: a link to the GitHub repository, also on the sign-in
  card; the apps' top bar shows the version as plain text). Middle: emoji `NavLink`s (Folders, Devices, Storage, Alerts with a red count of open
  problems, Log, and for admins Users and Server log). Bottom: the user's name, sign-out and the theme switch (light → dark → system). The
  credits line ("by CHDS · built with Claude", `components/Credits.tsx`) is only under the sign-in card; in full they are
  the Account page's Credits card and the apps' Settings → About. Collapsed it is a 48 px icon
  rail. Under 768 px it starts collapsed and the expanded sidebar is an overlay drawer with a backdrop. The
  document never scrolls: `.app-main` does, so nothing can widen the page.
- **Tokens** (`src/index.css`, nopds's names in plain CSS): `--bg --surface --surface-2 --border --text
  --text-muted --input-bg --accent --accent-hover --accent-contrast --accent-faint --accent-soft --success
  --warning --danger`, plus derived `--*-faint`/`--*-line` (`color-mix`) and `--qr-*`, `--shadow`. Each is written
  once on `:root` as `light-dark(light, dark)`; `color-scheme` picks the half (`light dark` until the script sets
  `data-theme`, so the OS setting decides before it runs).
  `hooks/useTheme.ts` sets `data-theme` (`applyTheme()` runs in `main.tsx` before the first render) and keeps
  the choice in `localStorage` (`theme`, `sidebarCollapsed`), always inside try/catch.
- **Palette:** dark: deep plum surfaces (`#130c17` / `#1d1323`), accent fuchsia `#c026d3`, hover `#d946ef`.
  Light: lilac-white (`#faf5fb` / `#ffffff`), accent `#a21caf`. Siblings' palettes (indigo, sky, teal, orange,
  green, walnut, gold) are taken. Components never hard-code colours; new UI uses the tokens.
- **Patterns:** flat `.card`s; `.panel` for a box inside a card (sub-forms, pickers); `.scroll-list` for a bordered list
  that scrolls; `.choice` for selectable cards (types, snapshots); `.hint` for quiet text (a paragraph, or a line under a
  field or table value); `.pill` + `pill-accent|success|warning|danger` for badges, always through `StatusPill`;
  `.dialog` for the in-page dialogs; `MoreMenu` (⋯) for a card's or row's rare actions; `details.advanced` for rarely
  changed form settings; buttons (primary, `.secondary`, `.danger`, `.small`, `.link`). Inline styles only
  for computed values (a meter's width, a calendar's colour). Tables sit in `.table-wrap` (scrolls inside the card if still
  too wide); long values use `td.wrap`. `table.stack` + `data-label` on cells turns rows into labelled cards
  below 700 px. Every page must fit 390 px with no horizontal scroll.
- **Snapshot ids** are Guid v7 (`Repository.NewSnapshotId`): the leading digits are a timestamp. People see the
  last 8 hex digits (`Repository.ShortSnapshotId`, `shortSnapshotId` in the UI); `Repository.FindSnapshots`
  matches a prefix or a suffix.

## Web UI code structure

`src/async-ui/src`:
- **`api.ts`**: the API only (axios, session refresh, one function per endpoint, the DTO types). Types used only
  inside it are not exported. Labels, defaults and other UI helpers live in `utils/`.
- **`utils/`**: `format.ts` (`formatBytes`, `formatDate` date and time, `formatDay` date only, `relativeTime`,
  `plural(n, one, many?)`), `folders.ts` (`FOLDER_TYPES`, `folderTypeLabel`, `RETENTION_PRESETS`, what a phone backs up), `devices.ts` (`BROWSE_HINTS`,
  `canBrowse`, `wakingText`), `storage.ts` (storage types and fields, `parseQuota`, `askQuota`), `alerts.ts` (kinds,
  `alertTone`, channel types and fields), `presets.ts`, `excludes.ts` (exclude patterns as devices apply them), `links.ts` (`REPOSITORY_URL` and the credits' links).
- **`hooks/`**: `useResource(fetcher, events, fallback)` loads on mount, again on the named SignalR events and after a
  reconnect, and returns `{ data, error, reload, setData }` (`data` is null until the first answer; key the component to
  change what it loads). `useAction(after?)` runs a call with `busy` / `busyKey` / `error` and returns whether it worked.
  `useDialogs()` gives `confirm(options)` and `prompt(options)` as promises. `useSyncEvents(onEvent?)` returns the live
  state; every caller shares one hub connection, opened while anything listens, and gets a synthetic `reconnected` after
  a reconnect. A page that needs fresh data names the event that says so; only
  the Log page polls (an event per log line would be many, and sending one can log again).
- **One panel convention:** create, edit and delete open in a `Dialog` (`wide` for the big forms); the footer has an
  optional `extra` on the left (Test, Copy), then Cancel, then the primary button, labelled *Add …*, *Save* or the verb.
  Rare and destructive actions go in the row's `MoreMenu` (fixed-position, destructive items last after a divider);
  rarely changed settings sit in `<details className="advanced">`. Each fact is shown once: usage only on Storage,
  problems only on Alerts (plus the sidebar count), credits on Account and sign-in, the version pill in the sidebar.
- **Code splitting:** every page but Login is `React.lazy` (`App.tsx`, one `Suspense` in `AppLayout`); `qrcode.react`
  and `@microsoft/signalr` are loaded with `import()` when first needed. No chunk may pass Vite's 500 kB warning.
- **`components/ui/`**: `Dialog` (native `<dialog>`, rendered into `<body>` so a dialog can open over another: its submit and
  Escape stop at its own dialog; `picker`: wide, a fixed height, its `.picker-body` list the only thing that scrolls), `InfoTip`
  (an ⓘ beside a label, legend, heading or checkbox; its explanation in a top-layer popover placed under it, never clipped or
  scrolling; a `span`, not a `button`, so it never becomes a `<label>`'s control), `ConfirmDialog` (`danger`), `MoreMenu`, `PromptDialog`
  (`type` text/number/password, `validate`), rendered one at a time by `DialogProvider` (around the routes in `App.tsx`);
  `StatusPill` (`tone`: neutral, accent, success, warning, danger); `Loading`, `Empty`, `ErrorMessage`. Pages never call
  `window.confirm`/`prompt` or build pills, loading or error markup by hand. Explanations (how a setting works) go behind an
  `InfoTip`, not in a `.hint` under the field; what needs doing (a problem, an offline device) stays visible. Lists to pick from
  (a device's folders, albums/accounts/calendars, the ignore tree) open as `picker` dialogs over the form, never inline in it.
- **Shared pieces**: `SettingsForm` (a typed settings form in a wide dialog, Test in the footer: storage back-ends and
  alert channels, each page adds its own extras), `SelectionFields` (what a phone backs up: albums, accounts or calendars), `FileTable` + `Crumbs`
  (both file browsers), `PurgeOption` (delete the stored data too, with the type-the-name check),
  `DeleteFolderDialog`, `DeleteUserDialog`, `AddDeviceDialog`, `RecoveryKeyDialog`, `ConvertFolderDialog` (*Convert…*),
  `ConflictNotice` (a save answered 409).

## Web UI: folders and snapshot browsing (M2)

**Folders page** (`src/async-ui/src/pages/Folders.tsx`, the default page after sign-in):
- Lists folders as cards: at most two pills (type with encryption; one health state: Not set up yet, Verify failed,
  Freeing space failed, No recovery key, Verified, Not verified yet), storage, path, interval and size; per device its
  local path, direction, one state pill (removed / alert / paused), a Conditions pill and the last sync result. Card
  actions: Snapshots/Files, Edit, ⋯ (Recovery key…, Delete folder…); a device row's ⋯ has Remove from folder….
- Create and edit with `FolderForm` (a wide dialog): one type picker (`FOLDER_TYPES`) when creating; Name and Sync
  every always; storage, directory and encryption only when creating (the edit dialog shows them as its sub line).
  Everything else is under Advanced, retention as presets (`RETENTION_PRESETS`) or Custom. Edits send `ExpectedRevision`, and a 409 shows "changed meanwhile" with a Reload button that rebuilds
  the form from the latest folder.
- Devices are attached, edited and detached with `FolderDeviceForm` (a dialog; preset and ignore tree under Advanced),
  which uses the same revision check.
- End-to-end folders whose repository is not ready show the *Not set up yet* pill (no CLI notice).
- Transport Backup folders have a *Snapshots* button, Mirror and TwoWay folders a *Files* button (see "Web UI:
  files, versions and trash of plain folders"); both open their browser inside the folder's card.
- Transport Backup folders have *⋯ → Recovery key…* (`RecoveryKeyDialog`: password or SSO confirm, then the
  key once with Copy and the offline restore command); a new folder's key opens the same dialog right after
  creation. Folders without a key (`recoveryKeyCreatedAt` null) show the *No recovery key* pill. `FolderForm` offers "take them
  over" with a recovery-key field when creating a Transport Backup folder.
- Backup folders fold the last prune and check into the health pill; its tooltip has the times, who ran them and
  the messages.
- `FolderForm`'s Advanced section has the housekeeping fields for Backup folders: days between prunes, days between checks, and
  the percentage of data a check reads back.
- **Live updates:** `useSyncEvents` connects to `/hubs/sync` (`@microsoft/signalr`). The token comes from
  `getAccessToken`, sent as `access_token` in the query. On `config.changed`, `folder.status` and after every
  (re)connect, the page reloads its data. Events sent while offline are lost, so a reconnect counts as "reload".
  Open forms keep their edits, because they are keyed by folder id and conflict generation, not by revision.

**Snapshot browsing** (`SnapshotsController`, `SnapshotService` + `SnapshotBrowser` in
`src/ASync.Api/Services/SnapshotService.cs`):
- **Which folders:** only Transport-encrypted Backup folders, which the server opens with
  `BackupRepositoryService.ServerKey`.
  - End-to-end folders answer 409 with a message pointing to `async-cli snapshots` and `async-cli restore`.
  - Mirror and TwoWay folders answer 400.
  - Owner only: anyone else gets 404, and a device token gets 403 (`Roles.Users`).
- **Endpoints** under `/api/folders/{id}/snapshots`:
  - `GET` lists snapshots, newest first, with the device's name.
  - `GET {sid}/tree?path=` returns one directory: directories first, then files, sorted by name.
  - `POST {sid}/download-link {path, zip, merge}` returns `/api/snapshot-downloads?t=<ticket>`, which streams a file
    with `Content-Length`, a directory as a ZIP (empty directories become entries, symlinks are left out), or a merged
    contacts/calendar file. There are no bearer-token download routes.
- **Download links:**
  - The ticket is a Data Protection time-limited payload (`DownloadTickets<T>`, purpose `ASync.Download.SnapshotDownloadTicket.v1`, 5 minutes)
    naming the user, folder, snapshot, path and kind.
  - The UI downloads through these links, so the browser streams to disk instead of buffering a blob. The
    download endpoint is anonymous: the ticket is the authorization, and the folder's owner is checked again.
- **Repository cache:** opened repositories are kept per folder (10 idle minutes) together with the set of
  snapshot ids listed *before* the index was loaded.
  - Snapshots are written after their data and index, so that set is exactly what the cached index covers.
  - A request for any other snapshot reloads the index first.
  - A read that hits a missing blob or pack (a prune meanwhile) reloads once and retries.
  - A prune drops the entry (`SnapshotService.Invalidate`): the server's own prune when it is done, and a
    device's prune whenever the gateway deletes something under `index/` or `data/` (only a prune does; packs
    go last, when the new index is complete). Without this a download, which streams and cannot retry, would
    fail part-way on an index from before the prune.
  - The cache drops an entry when `FolderBackendCache` hands out a new back-end instance.
- **Downloads take a shared repository lock**, so a prune cannot delete packs mid-download. ZIPs refresh the
  lock every 5 minutes. A failure after the response has started aborts the connection, so the browser shows a
  failed download rather than a truncated file.
- **Gotchas:**
  - Snapshot ids are validated as 32 lowercase hex characters before they become a repository path.
  - Paths go through `StoragePath.Normalize`, so `..` gives a 400.
  - `ZipArchive` still writes synchronously when an entry or the archive is disposed, even with the .NET 10
    async API, and Kestrel refuses synchronous writes. `SnapshotBrowser` (and `PlainBrowser`) therefore write
    through `SyncWriteBuffer` (`Services/ZipStreaming.cs`), which holds synchronous writes and drains them
    asynchronously after each entry.
- **Checks:** `SnapshotServiceTests` (unit tests on local repositories) and `ApiSnapshotTests`, which runs the real
  server on PostgreSQL: a device backs up through the gateway, then the owner lists, browses and downloads through links.
  `ApiSecurityTests` covers the refusals for other people and devices.

## Web UI: browsing a device's folders (task 17)

People attach a device to a folder by its local path. Typing `C:\Users\me\Documents` or `/storage/emulated/0/DCIM` from
memory is error-prone, so the device-folder dialog (`FolderDeviceForm`) has *Browse…*: a picker in which the **device
itself** lists its directories, live, through the server. Typing stays possible (offline devices).

**Protocol: SignalR client results** (`ISingleClientProxy.InvokeAsync<BrowseReply>("browse", BrowseRequest)`), chosen
over a request/response pair with a correlation id because the hub already gives everything such a pair would need:
the correlation, the answer routed back to the waiting call, cancellation (the server's timeout), and the failure when
the connection drops or the client has no handler. Nothing to store or expire, no second event name, and the device's
answer goes back on the connection it came from. The cost is one server (no backplane); ASync runs as one server
anyway. Shapes are in `ASync.Contracts/Browse.cs`:
- `BrowseRequest {path?, files, maxEntries, newFolder?}`: no path = the device's first starting point (home; a phone's
  internal storage). `newFolder` creates that subfolder of `path` first, then lists it.
- `BrowseReply {listing?, refusal?, message?}`; `BrowseListing {path, parent, crumbs[], entries[], more, places[],
  separator}`. `path` is canonical (absolute, `..` resolved; a typed path that is a link is resolved to its target);
  `parent` is null at the top (a drive, `/`, a phone's volume); `crumbs` are label + path from the top, so the web UI
  never splits device paths itself (Windows, UNC, phone volumes). `entries` are directories first, then symlinks, then
  files (ordinal, case-insensitive), each with name, kind, size (files), link target (symlinks), `unreadable`, `hidden`;
  directories carry their full path. `places` are the starting points: home, Desktop, Documents, Downloads, Pictures,
  Music, Videos (those that exist), drives on Windows (`Local disk (C:)`), `/` and the mounted volumes on Linux (removable
  media, /mnt, a container's volumes such as /data: real file systems outside the system trees, `DesktopBrowseScope.
  LinuxVolumes`) and /Volumes on macOS; on a phone the volumes (internal storage, SD cards, USB) and Download, DCIM,
  Pictures, Documents, Music, Movies.
- **Limits:** 2000 entries (`BrowseLimits.MaxEntries`; the server clamps what it asks for, the device clamps again), and
  250,000 characters of names and paths, so an answer always fits the hub's 1 MB receive limit (raised from SignalR's
  32 KB for this); the rest is counted (`more`, "… and N more"). 10 seconds (`BrowseLimits.Timeout`) for an answer.
- **Refusals** (`DeviceBrowseRefusal`): TurnedOff, NoAllFilesAccess, NotFound, Unreadable, OutOfReach, Invalid (not a
  full path, a file, a bad name), Exists (the new folder), Failed. The device never throws at the server.
- `DeviceBrowseState {allowed, needsAllFilesAccess}` is what the device reports with the hub method `ReportBrowse` when
  its connection opens (and reconnects) and whenever the setting or a phone's All files access changes. The server keeps
  it with the connection (`DeviceConnections`), never in the database, and tells the owner's pages `device.status`.

**Server** (`DeviceBrowseService`, `DevicesController`): `GET /api/devices/{id}/browse?path=&files=` and
`POST /api/devices/{id}/browse/mkdir {path, name}`, people only (`Roles.Users`; a device token gets 403, like every
people's endpoint, checked by `ApiSecurityTests`), rate-limited per person (`RateLimits.Browse`, 120 a minute: every click
is one, and each makes the device read its disk).
- Someone else's device: 404 (ownership before anything else, the mkdir body included).
- **The folder list does not wait for the live connection.** `SyncAgent.RunAsync` opens the hub and fetches the folders side
  by side (an iPhone woken by a push has about 15 seconds for the list), then fetches once more for what changed in between.
  Both have a time limit (`ConnectLimit`), and the first fetch is retried within seconds (`AgentStartTests`).
- **An asleep phone is woken.** Android freezes or ends the app in the background, and its hub connection goes; a
  device without a connection but with a UnifiedPush endpoint (and `Push__Mode` sending) is `Wakeable`, not `Offline`.
  Browsing it sends a `browse` wake-up (`IDeviceWaker` → `PushService.WakeAsync`, at most one per 20 seconds per device:
  the picker's next clicks wait for the same wake) and the request waits up to 30 seconds (`BrowseLimits.WakeWait`) for
  the device to connect and report its state (`DeviceConnections.WaitForReportAsync`), then goes on as for an online
  device (so a woken phone without All files access still gets that 409). A wake the push server refuses is a 409 at
  once, one that does not bring the device in time a 409 "did not wake up… open ASync on it". On the phone, the
  `browse` reason does not run folders: `BackgroundWork.Wake` enqueues the expedited `BrowseWakeWorker`, which starts the
  agent, opens a fresh hub connection (`AgentRuntime.WakeForBrowsingAsync` → `SyncAgent.RefreshLiveConnectionAsync`: a
  process thawed from the freezer still believes in its old socket and would notice only after the 30-second server
  timeout and a reconnect delay; a connection opened in the last 10 seconds, i.e. a cold start, is kept; after opening the fresh one the agent reloads its folders, since events sent while the old one was dead are lost — task 19 found a folder attached at that moment arriving minutes late), and keeps the
  process online until 90 seconds pass without a listing request (`AgentRuntime.LastBrowseAt`), at most 5 minutes.
  Desktops and the CLI agent register no push endpoint: they are online or offline. The web UI says "Waking <device>…
  this can take up to 30 seconds" for a `Wakeable` device.
- 409 with a message for people: revoked; offline (no hub connection); turned off; a phone without All files access
  ("choose the folder in the app, or turn on All files access"); an older app or agent that never reported a state
  ("update it, or type the path"). These are decided from what the device reported, without asking it.
- The device's newest connection is asked. Its refusals map to 409 (turned off, no access, exists), 404 (not found),
  400 (invalid), 422 (unreadable, out of reach), 502 (failed); no answer in time is a 504, a broken connection a 502.
- `DeviceDto.Browse` (`BrowseAvailability`: Available, Offline, Wakeable, TurnedOff, NoAllFilesAccess, Revoked) is the
  same decision, for the Devices page and the form's hint.
- **Nothing is stored or logged** beyond a line per request on the device (path and entry count); listings pass through.

**Device side** (`ASync.Client.Core/Browse`): `DeviceBrowser` answers with an `IBrowseScope`: `DesktopBrowseScope`
(Windows, Linux, macOS: the CLI agent `async-cli run`, the agent service `async-cli|async-desktop service run`) or the
Android head's `PhoneBrowseScope` (in-process agent). `SyncAgent.Browser` registers the hub handler (run off the receive
loop with `Task.Run`, so a slow disk does not hold up events) and reports the state; `AgentRuntime` builds it from
`AgentOptions.Browse` (null: no browsing). Rules:
- **Symlinks** are listed with their target and never followed: not opened, not counted as directories, not probed.
- **Unreadable directories** in a listing are marked (the device tries to open each directory entry, within a 3-second
  budget per listing); only the requested directory itself being unreadable refuses the request.
- **Phones** (`PhoneBrowseScope`, linked into `ASync.App.Tests`): only with All files access; only under a volume (the
  parent of a volume's root is null: /storage/emulated cannot be listed anyway); Android/data and Android/obb are never
  listed, opened or created (`PhoneStorage.IsUnreachable`/`Check`, the same rules as the in-app picker and the guarded
  tree). SAF document trees are not browsable from the web: they need the system picker, on the phone.
- Paths are pure strings in `BrowsePaths` (both styles whatever the OS, so Windows paths are unit-tested on Linux):
  canonical form (`c:/x//y\` → `C:\x\y`, `C:` → `C:\`, UNC roots kept, `C:foo` refused as relative), parent, crumbs,
  child, valid new folder names (Windows' reserved names and characters on Windows).

**The setting "Allow browsing folders from the web"** (default on; since task 19 it also covers a phone's photo albums, see "Extra
data sources") belongs to the agent, since the agent answers:
`agent-settings.json` in its config directory (`AgentSettings`), changed with the control operation `set-browsing
{enabled}` (still protocol 1; `AgentStatusDto.Browsing {allowed, locked, unavailable}`). The desktop app and the Android app show it in Settings ("This device"); the CLI has
`async-cli browsing [--on|--off]` (through the running agent, else it writes the file). `async-cli run --no-browse`
and `ASYNC_ALLOW_BROWSE=0|false|off|no` (any host, e.g. the Docker image or a service unit) force it off for the
process: the status says `locked`, the app's checkbox is disabled with the reason, and `set-browsing on` is refused.

**The device's log** (`GET /api/devices/{id}/log?levels=…`, `DeviceLogService`) uses the same connection (the client result `log`), wake-up,
ownership check and setting; All files access does not matter. `DeviceBrowseState.Log` tells whether the app can send it (1.12). The server
unpacks the reply with a size limit and stores and logs nothing of it.

**Why this is safe enough.** Browsing shows the owner directory and file *names* (never contents) on their own device,
which the device already reads as that account, and only to a session of that same person; a device token cannot ask
(a stolen device token could already read every folder of that device). The device answers only while online and
allowed, refuses what its platform keeps out of reach, and creates nothing but an empty folder that the person named.
An admin cannot browse other people's devices (ownership is checked, not roles). People who don't want it turn it off
per device, or force it off where the agent starts. An agent installed system-wide (`service install --system`: root or
LocalSystem) lists names anywhere on the machine; that is the account the owner chose for it, and such units are where
`ASYNC_ALLOW_BROWSE=0` belongs when that is too much.

**Web UI** (`components/DeviceFolderPicker.tsx`): a picker dialog of its own over the form, at the typed path (falling back to home
when it does not exist): starting points as buttons, ← Back (its own history), ↑ Up (the listing's parent), breadcrumbs,
the path, the list (folders open on click; unreadable ones 🔒, links ↪ with their target, files greyed with their size;
hidden entries behind "Show hidden (N)", files behind "Show files"), "… and N more", *New folder here…* (the footer's left), *Use this
folder* (its primary button: fills the path field). The new folder's name field has its own Enter handling (it creates, it does not pick). An unavailable device (409/502/504) shows the server's message with "you can
still type the folder's path". The Devices page has no Browse… of its own (C4): browsing happens only to pick a folder. It reloads on `device.status`.

**Tests:** `ASync.Tests`: `BrowsePathsTests` (both path styles, names), `DeviceBrowserTests` (order, sizes, files off,
the entry and size limits, symlinks listed and a linked path resolved, an unreadable subdirectory marked and an unreadable
directory refused, hidden and out-of-reach paths, turned off and unavailable, bad paths, new folders, Linux mounts and
Windows drive labels), `DeviceBrowseServiceTests` (owner, offline, revoked, turned off, no All files access, an old
agent, timeout, a broken connection, every refusal's status, the newest connection, the clamp; an asleep phone woken and
answering, woken but without All files access, not waking in time, a refused wake-up, no push), `AgentBrowsingTests` (the
setting over the control channel and kept, forced off, the variable), `ApiBrowseTests` (PostgreSQL: a real hub client
answering the client result over the test server, list, mkdir, 404 for another person, 403 for a device token, turned
off, offline; a person cannot `ReportBrowse`); `ASync.App.Tests`: `BrowsingTests` (the setting in Settings, a refused
change undone, locked, an old agent, the phone's note, the checkbox at 360 px, the phone scope's volumes, crumbs,
Android/data and obb, new folders, no access). `scripts/e2e-sync.cs` browses the running CLI agent B, creates a folder,
attaches B there and syncs into it, then `async-cli browsing --off/--on`. `scripts/smoke-android.sh` browses the
emulator's storage root through the API with All files access on, and gets the 409 with it off; with ntfy installed
(its UnifiedPush section) it also browses the phone with the app's process killed: the server wakes it, it connects, and
answers (with its "no All files access" refusal at that point of the run).

## Adding folders from the apps (task 18)

Asked for: "add folders from the Android app too". Until now only the web UI made folders and attached devices; a phone
had to wait for a computer. Now the shared app (`ASync.App`, so the Android and desktop apps) has *New folder…* and
*Add to a folder…*, and devices have endpoints of their own for it, gated by a per-device flag the person controls.

**Server** (`SyncController`, `Roles.Device`; the rules in `FolderService`):
- `GET /api/sync/folders/options` → `DeviceFolderOptionsDto {mayAddFolders, refusal, storages[], folders[]}`: the storage
  back-ends the owner may use (`DeviceStorageOptionDto {id, name, type, shared}`: no settings, no secrets, no usage) and
  the owner's folders this device is not in (`DeviceJoinableFolderDto`: name, mode, encryption, kind, back-end name, root,
  repository ready, the names of its active devices). With the flag off the lists are empty and `refusal` says where to
  allow it.
- `POST /api/sync/folders {folder: SaveFolderRequest, localPath, direction}` → `DeviceFolderCreatedDto {folder, recoveryKey}`
  (no-store when it carries a key): `FolderService.CreateAsync(owner, folder, ct, FirstDevice(device, localPath,
  direction))`, the very method `POST /api/folders` uses, so every rule is the same (the owner's back-ends or shared ones
  only, no overlapping roots, no `.async`, the non-Files kinds Backup-only, a deleted folder's data still
  being purged, a Transport Backup repository with its recovery key, taking over an existing repository with one). The
  membership is validated before anything is made on the storage (a refused local path or a Mirror without a direction
  leaves no repository behind) and saved with the folder in one `SaveChanges`.
- `POST /api/sync/folders/{id}/join {localPath, direction, expectedRevision}` → `DeviceFolderDto`: `FolderService.JoinAsync`
  = `AttachDeviceAsync` (the web UI's) for the calling device only; a folder of someone else is 404, one it is already in
  409 ("already syncs"), a stale revision 409.
- `POST /api/sync/folders/{id}/leave` → 204: `DetachDeviceAsync` for itself (404 when it is not in the folder). Not behind
  the flag: leaving only takes this device's own access away, which it could already stop by pausing the folder (its own
  `PATCH`), so a device attached in the web UI can always stop a folder from its side. A revoked device: 403.
- With `Device.MayAddFolders` off, create and join answer **403** `{message: "Adding folders from this device is
  turned off. Allowed in the web UI under Devices (\"May add folders\")."}` (`FolderService.DeviceMayAddFolders`). A revoked
  device's token is refused before (401, `OnTokenValidated`).
- **Live:** creating sends `config.changed` to the device (its agent loads the folder) and to the owner's pages (people's
  creates now too); join and leave go through `SaveAndNotifyAsync` like the web UI's attach and detach (`config.changed` to
  the folder's devices and the owner). Content changes then flow as always (`folder.changed`).
- **The flag:** `PATCH /api/devices/{id} {name?, mayAddFolders?}` (people only; the rename endpoint, now
  `UpdateDeviceRequest` with both fields optional). A change sends `config.changed` to the device and `device.status` to the
  owner's pages. `DeviceDto.MayAddFolders` shows it, also to the device itself (`GET /api/device-auth/self`).

**Why widening a device's rights is acceptable, and where it stops.** A device token could already read and change every
file of every folder it is in (the gateway), so a stolen token was already serious; what it could not do was reach
anything else. With the flag, a device can additionally (1) create folders for its own owner, (2) attach *itself* to the
owner's other folders and so read their data; (3) detaching itself needs no flag (it only narrows what the token
reaches). It still cannot: attach or detach another device
(the request names no device; the caller's id comes from the token), see or use another person's folders or back-ends
(ownership is checked as for people: someone else's folder is 404, someone else's back-end "Choose one of your storage
back-ends"), see a back-end's settings or secrets (names and types only), change a back-end, a folder's settings after
creation (edits and deletion stay in the web UI), devices, enrollment codes, users or the account. Point (2) is the real
widening: a stolen phone token could join the owner's other folders. Hence the flag, controlled only by the person (a
people's endpoint), shown on the Devices page, off where devices are provisioned in bulk (reusable codes: scripted CLI
agents in CI or on servers, which never need it and whose tokens live in environment files and images) and off for every
device from before the migration (nobody chose it for them). Phones and desktops enrolled one by one, by a person holding
the phone or approving in the browser, get it on, because that person is exactly the one who wants to add folders from
there. End-to-end folders keep their content safe from it anyway (a device that joins has no passphrase). Revoking the
device stops all of it at once, as before. Every create is logged with the device id.

**Agent** (`AgentRuntime`, control ops `folder-options`, `create-folder`, `join-folder`, `leave-folder`; `AsyncApiClient`
`GetFolderOptionsAsync`, `CreateFolderAsync`, `JoinFolderAsync`, `LeaveFolderAsync`): the local path is checked with the
platform's `ILocalTreeFactory.Validate` first (a relative path, a phone path without All files access, Android/data…); the
server's refusals come back as the agent's message (`ControlException`), an unreachable server as "Cannot reach the
server, so nothing was changed: …", an older server (a bare 404/405) as "The server cannot add folders from devices yet:
update it."; then the agent reloads its folders, so the new one runs at once. `leave-folder` treats a folder the server no
longer lists for this device (deleted, or detached in the web UI meanwhile), or a 404 with our message from the leave
itself, as already left: it reloads (the worker stops) and answers "… it was already removed on the server", not an error. The desktop app reaches these over the
control channel, the phone apps in process (`InProcessAgentConnector`).

**App** (`AddFolderViewModel`, `Views/AddFolderView.axaml`, a cover over the page like the settings, opened by the dashboard's *Add folder…*, closed by Back after the folder picker; tabs *New folder* and *Existing folder*):
- It asks `folder-options` first. With the flag off it shows the refusal ("… Allowed in the web UI under Devices") with *Try
  again*; a 403 arriving later (switched off while the form was open) comes as a refused `ControlException`
  (`ControlResponse.Refused`) and turns into the same. The form is a folder kind (`FolderKind`) and a mode (`SyncMode`),
  chosen together from one list of types, plus the encryption (`FolderEncryption`).
- *New folder,* in the web form's order and words (task C6): the type picker (Backup "Snapshots you can go back to",
  Two-way sync, Mirror, and a phone's Photos & videos, Contacts, Calendars); Mirror direction ("Upload: this phone is the
  original", "Download: this phone gets a copy"); name; storage (a combo of the owner's back-ends: "NAS (SFTP)", "Server
  disk (Server disk, shared)"); the directory on the storage, filled in from the name ("Holiday Photos" →
  `holiday-photos`) until edited; Sync every (5 min … once a day, default an hour); Encryption (the web's three choices
  with their hints); the folder on this device. *Advanced* holds Wait after changes, the preset, what to ignore and
  "Where photos go" (the path template). Retention and the rest keep the server's defaults and are edited in the web UI.
- *Existing folder:* the folders the device could join with what they are ("Mirror · NAS: music · laptop"), the
  direction for a Mirror folder, where it lives here.
- **Where it lives** comes from the platform's pickers: on a phone the All files access picker (`LocalFolderViewModel` with
  an apply that fills the form instead of calling `set-path`) or, without the permission, its explanation and the system's
  document-tree picker; on desktops the native folder picker or a typed path.
- **Afterwards:** the page closes with the agent's message. A new end-to-end folder opens the encryption setup
  (`UnlockViewModel` setup mode, M4-2: passphrase twice, recovery key once); a new Transport Backup folder shows its
  recovery key on the page until *I have written it down* (not kept); joining an end-to-end folder opens *Unlock* (or the
  setup when its repository is not made yet). Refusals (overlapping roots, a changed folder, offline) stay on the form,
  which keeps what was typed.
- The dashboard's hint for an empty device names the button.
- **Stop syncing here…** in every folder card's ⋯ menu (`FolderViewModel.AskLeave`/`ConfirmLeave`/`CancelLeave`): a dialog
  asks first ("Stop syncing "Docs" on this phone?", nothing deleted, *Add folder* brings it back), then
  `leave-folder`; a refusal stays on the card with the agent's message, success closes it and the card goes with the next
  status. A document-tree (`content://`) folder gives its permission back (`IStorageAccess.ReleaseTree`).

**Web UI:** the switch is *May add folders from its app* in the device's *⋯ → Details…* dialog (C4; it was a column).
Where a folder came from is no longer shown.

**Also (task 17's open item):** the browsing starting points of an agent no longer include its own config directory
(`DesktopBrowseScope.HiddenPlaces`, set by `AgentRuntime` to the store's root): the Docker image's `/config` volume (the
device's key) looked like a data volume.

**Tests:** `ASync.Tests`: `ApiAddFoldersTests` (PostgreSQL: the flag's defaults per enrollment kind, only the owner
switches it, a device token cannot; options with names and types only and nothing of another person; create for the
owner with only this device attached and "added from", the live `config.changed` to the owner's hub connection, the web
UI's rules — overlap, another person's back-end, Mirror without a direction, end-to-end Mirror, no local path, nothing
left on the storage —, a Transport Backup's recovery key with no-store, an end-to-end one not ready; editing and deleting
it in the web UI; join for itself only (a smuggled `deviceId` ignored, the other device's row unchanged), twice and a
stale revision 409, another person's device 404, leave; with the flag off 403 with the message on create and join and empty
options, while leave still works (204, then 404); revoked → 401), `ApiSecurityTests` (the new endpoints classified as device endpoints from the routing table:
403 for people, 404 for another person's device), `DeviceBrowserTests` (a hidden place's mounts not offered).
`ASync.App.Tests`: `AddFolderTests` (options asked, defaults, the root following the name, everything sent, end-to-end
into the setup, the recovery key shown and dropped, the server's refusals and offline kept on the form, the flag off and
*Try again*, a 403 later, an old agent, joining with a direction and an end-to-end folder's unlock, nothing to join, the
phone's All files access picker and the system picker filling the form, Back, the view wired and fitting 360 px, the
refusal in the view), `LeaveFolderTests` (asked first, cancel, the agent's leave, the card gone with the next status, a
refusal kept, a document tree released, the Photos wording, the view at 360 px). `scripts/e2e-sync.cs`: B (one-time code) creates a TwoWay folder through the device endpoints,
"added from B", an overlapping root refused, A joins it with its device token and both sync, A leaves, the flag off →
403; the Docker agent (reusable code) has it off and offers `/data` but not `/config`. `scripts/smoke-android.sh`: New
folder at a real path through the in-app picker, synced both ways with async-cli; Add to a folder made in the web UI;
the flag off → the app's refusal.

## Folder presets and ignore rules (task 27)

**Per-device excludes.** Every device in a folder ignores the folder's own `Excludes` (edited in the web UI's folder form) plus its
membership's `FolderDevice.Excludes`: what *this* device leaves out (the ignore tree's choices, a preset's patterns). Devices apply
`DeviceFolderDto.AllExcludes` (`ExcludeRules.Combine(Excludes, DeviceExcludes)`) everywhere they used the folder's: the syncer's
`Glob`, the backup's, the local watcher. An excluded path is left alone on both sides for that device only (TwoWay: neither uploaded
nor downloaded nor deleted there; other devices still sync it), which is why it is per membership and not per folder. A change of
the combined list makes the next run list the storage in full, as a change of the folder's excludes did (`RemoteExcludes`).

- Set by the web UI (`AttachDeviceRequest.Excludes`), by the device for itself (`UpdateDeviceFolderRequest.Excludes`, and with
  `DeviceCreateFolderRequest` / `DeviceJoinFolderRequest`); null keeps them, `[]` clears them. Cleaned like the folder's
  (`ExcludeRules.Clean`: trimmed, no empty lines, no duplicates); at most 200 patterns of at most 1000 characters.
- Shown in `FolderDeviceDto.Excludes` (the web UI's *Ignores N* pill), `DeviceFolderDto.DeviceExcludes`, and to the apps in
  `FolderStatusDto.FolderExcludes` / `DeviceExcludes`.
- Control channel: `set-excludes` (folderId, excludes: the whole list), and `join-folder` / `create-folder` carry them.

**Pattern rules** are the engine's `Glob`, repeated in `ASync.Contracts.ExcludeRules` (the apps and server do not reference the
engine) and in the web UI's `utils/excludes.ts`; `PresetTests` checks the C# copy matches `Glob` case by case. The ignore tree writes
one anchored pattern per entry (`ExcludeRules.ForPath`: `/Videos/raw`; `*` in a name becomes `?`, as `Glob` has no escapes).
Unticking a folder replaces the patterns of entries inside it; ticking it again removes only its own. Entries another pattern
matches (a wildcard, the folder's excludes, an ignored folder above) are shown unticked and locked, with the pattern that does it.

**The ignore tree.** Web UI: `IgnoreDialog` (`IgnoreTree.tsx`), a picker dialog over the device-folder form (*Choose what to ignore…*;
it edits a draft, Done hands it back); it lists through the
device browse endpoint (task 17), so it needs the device online and browsable; offline, patterns can still be typed. Apps:
`IgnoreViewModel` / `IgnoreView`, a dialog overlay, opened from *New folder* / *Add to a
folder* (*Choose what to ignore…*) and from each Files folder card (*Ignored here…*, saved with `set-excludes`). It reads the folder
with `System.IO` (hidden entries too, links not followed, 1000 entries per directory); a folder chosen with Android's picker (a
`content://` tree) has no tree, only patterns.

**Presets** (`ASync.Contracts.FolderPresets`): ready-made device folders, each a root (`Home`, `InternalStorage`,
`RemovableStorage`), a subfolder and the device's patterns. `FolderPresets.For(platform)` gives a device's own system's; `Unknown`
and `Cli` (the system is not known: the CLI agent runs anywhere) get all of them, iOS none (apps only reach their own documents).
`GET /api/devices/presets?platform=` serves them to the web UI (people only). Today: Windows (user folder with roaming settings;
personal files only), macOS (home with Library; personal files only), Linux (home with dot-files; personal files only), Android
(internal storage without the Android folder; internal storage with Android/media; SD card without the Android folder; SD card's
DCIM). The roots resolve on the device's browse places (`FolderPresets.Resolve`): Home is the Home place; a phone's volumes are
`Storage` places, and `BrowsePlace.Removable` (new, sent by the Android app) marks SD cards and USB drives; for older devices any
storage outside `/storage/emulated` counts as removable. One choice per SD card. The web UI asks the device (a browse of its home)
when a preset is chosen; offline, it fills the patterns and asks for the path to be typed. The apps resolve locally (the user
profile on computers, the volumes on phones); a phone without All files access gets the explanation first (`LocalFolderViewModel`).

Tests: `PresetTests` (presets per platform, every system has several, Android/media kept or not, the desktop presets' main
patterns, roots and SD cards, `ExcludeRules` against `Glob`, `ForPath`), `ApiDeviceExcludesTests` (attach, kept when not sent,
the device's own view, set/cleared by the device, 200 limit, create and join with excludes, presets by platform and people-only),
`ControlChannelTests` (`set-excludes`, `join-folder` with and without), `ASync.App.Tests` `IgnoreTests` (ticks, folder replacing
inner patterns, locked entries and notes, typed patterns, save/failure, document tree and unreadable folder, presets on a Linux
computer and a phone with an SD card, the explanation without All files access, join and create sending the patterns, the card's
*Ignored here…* through `set-excludes`, the dialog at 360 px and Back).

## Web UI: files, versions and trash of plain folders

Gap item 5. Code: `PlainFilesController`, `Services/PlainFileService.cs` (`PlainBrowser` + `PlainFileService`),
`components/PlainFileBrowser.tsx`. The same patterns as the snapshot browser, on the plain layout.

- **Which folders:** Mirror and TwoWay folders (without end-to-end encryption, the only kind there is for now; an
  end-to-end one would answer 409). Open-layout Backup folders **read-only**: `GET` and `download-link` of current files (no snapshot
  needed, so an unfinished first backup shows too); versions, trash and restores answer 400 (`PlainFileService.ReadOnly`), and the UI has
  *Files* beside *Snapshots*, without the tabs. Repository-layout Backup folders answer 400. Owner only: anyone else gets
  404, a device token 403 (`Roles.Users`).
- **Endpoints** under `/api/folders/{id}/files`:
  - `GET ?path=` one directory as it is on the storage: directories first, then files, by name, with size,
    modification time and the number of versions of each file (one non-recursive listing of
    `.async/versions/<dir>`). `.async/` is not listed.
  - `GET history?path=` a file's versions, newest first, with `stamp`, time replaced, size, and whether the file
    exists now. `GET versions` every file that has versions (also deleted ones). `GET trash` the trash grouped by
    the minute of deletion, with totals.
  - `POST download-link {source: Current|Version|Trash, path, stamp?, zip}` → `/api/file-downloads?t=<ticket>`
    (Data Protection purpose `ASync.PlainDownload.v1`, 5 minutes, names user, folder, source, path, stamp and
    kind; the anonymous endpoint checks the owner again). There is no bearer-token download route.
    ZIPs are of current directories only and hold files only (the plain layout syncs no empty directories).
  - `POST restore {items: [{source: Version|Trash, path, stamp}], onConflict: Refuse|Rename|Replace}`.
  - `DELETE trash?confirm=true` empties the trash (400 without `confirm`).
- **Identifying versions and trashed files:** the client sends (path, stamp), never a storage path. The server
  builds `.async/versions/<path>~<stamp>` or `.async/trash/<stamp>/<path>` with `PlainStore.VersionStoragePath`/
  `TrashStoragePath`, after `StoragePath.Normalize` (`..` → 400), refusing `.async/…` as a path and anything that
  is not a stamp (`yyyyMMddTHHmmssfffZ-xxxx`, lowercase hex) → 400.
- **Restores:**
  - A version replaces the current file, which becomes a version (`PlainStore.RestoreAsync`): nothing is lost,
    so there is no conflict to ask about.
  - A trashed file goes back to its original path. If that path is taken now: `Refuse` (the default) checks
    every item first and answers 409 `{message, conflicts}` without changing anything; the UI then offers
    `Rename` (`name (restored 2026-11-14 1203).ext`, then `… 2)`) or `Replace` (the existing file becomes a
    version). A path taken during the request itself (the same file restored twice) is renamed. A directory in
    the way is always renamed around. The emptied `.async/trash/<stamp>/…` directories are removed.
  - **The folder's lease:** a restore takes the same lease a device's reconcile takes (`FolderLeaseService`), under
    a holder id of its own per request (so two restores exclude each other too), renews it every 45 seconds of
    work, and releases it before notifying. While a device holds it the answer is 409 "<device> is syncing this
    folder right now"; nothing waits (the person tries again, as with purges). A device that asks for the lease
    meanwhile gets its usual 409 and retries after 30 seconds.
  - **Afterwards** every device of the folder gets `folder.changed` (originDeviceId `Guid.Empty`). TwoWay and
    Mirror Download agents sync at once and pull the file: its size and modification time differ from their
    `SyncState`. Mirror Upload agents ignore the event, and their next run makes the storage equal to their
    folder again, undoing the restore. The result's `warning` names the (unpaused) Upload devices, and the UI
    says it up front on the Versions and Trash tabs.
  - Emptying the trash takes no lease: a device only adds to the trash (and its clean-up deletes from it), and
    only what was listed is deleted.
- **UI:** *Files* on Mirror/TwoWay folders (next to *Snapshots* for Backup ones) opens a card with three tabs.
  *Files*: breadcrumbs, a `table.stack` (fits 390 px), Download / ZIP, and *Versions (n)* per file, which opens
  that file's history (Download, Restore with a second click to confirm). *Versions*: every versioned file, each
  opening the same history. *Trash*: groups with *Restore all*, per-file Download/Restore, and *Empty trash…* with
  a confirmation. A refused restore shows the conflicting paths with *Keep both* / *Replace* / *Cancel*. The views
  reload after a restore and when a device reports a sync.
- **Checks:** `PlainBrowserTests` and `PlainFileServiceTests` (local `PlainStore`: listing, `..` and `.async`
  refusals, bad stamps, history, version and trash restores, conflicts, ZIP, empty trash, lease refusal and release,
  notifications, the Upload warning, tickets) and the e2e test's "web UI: files, versions and trash" section.

## CLI agent: Docker image and end-to-end test (M2)

**Image** `async-cli` (`Dockerfile.cli`):
- A framework-dependent publish on `dotnet/runtime:10.0`, cross-built with `--platform=$BUILDPLATFORM` and
  `-a $TARGETARCH`. It runs as the image's `app` user (uid 1654).
- `ASYNC_CONFIG_DIR=/config` (a volume), `ENTRYPOINT async-cli`, `CMD run`. `run` enrolls first from
  `ASYNC_SERVER`, `ASYNC_ENROLL_CODE` and `ASYNC_DEVICE_NAME` when there is no identity yet.
- `FileClientStore` doesn't fail when it can't chmod the root of `/config` (a mount owned by someone else);
  the files in it are still 0600.
- CI builds it next to `async-server` (job `images` in `docker-publish.yml`).
- `Directory.Build.props` reads `VERSION` into `<Version>`, which is what `async-cli --version` and the
  `AppVersion` that devices report show. Before this they showed 1.0.0.

**Sign-in load:**
- Every CLI command is a new process, so `AsyncApiClient.TokenCache` reuses the token in `token.json`. A
  401 still forces a fresh sign-in.
- The server limits `challenge` and `token` with their own per-IP policy, `RateLimits.DeviceSignIn` (240 a
  minute), not the 30 a minute of `Auth`. Many agents can share one address (containers on one host, devices
  behind one router), and sign-in needs the device's private key anyway.

**Revocation of a running agent:**
- The server keeps the open hub connections of devices in `DeviceConnections`. `DELETE /api/devices/{id}`
  aborts them, because the hub checks tokens only when a connection opens.
- The agent's reconnect signs in afresh. A 401 from `api/device-auth/token` becomes a
  `DeviceRevokedException`, and `SyncAgent.RunAsync` stops every folder and throws it.
- `async-cli run` therefore exits with code 1 and an explanation, instead of retrying forever.

**Snapshots** record the device's name as the host name (`BackupOptions.Hostname`). The machine name would be
a random id in a container.

**End-to-end test** (`scripts/e2e-sync.sh` → `scripts/e2e-sync.cs`, CI job `e2e`):
- **Setup:**
  - It builds the CLI and the image.
  - It starts the compose stack as project `async-e2e` on `ASYNC_PORT` (default 5190), next to any dev stack
    on 5100.
  - It removes the stack afterwards (`KEEP=1` keeps it).
- **Two agents** run as local `dotnet async-cli.dll` processes with their own config directories. The person's
  side goes through the REST API: the admin account, a Local back-end under `/data/e2e-<time>`, folders,
  codes, attaching devices and revoking.
- **Checks:**
  - TwoWay both ways (including a 3 MB file), conflict copies, and deletions into the local and remote trash
    and versions.
  - Pause and resume, set-path, the mass-deletion guard and a missing local folder.
  - Mirror Upload and Download.
  - The web UI's files, versions and trash (a TwoWay folder): A edits a file twice and deletes one; through the
    API the listing (no `.async`, version counts), history, downloads by link (current, version, trashed, ZIP), the
    refusals (`..`, `.async`, a forged stamp or ticket, a device token), a restore refused while A holds the lease,
    then restoring v1 and the trashed file, which both agents pull back; a trash conflict (409, then Rename);
    emptying the trash; and the Upload warning of a Mirror restore.
  - Transport Backup with a byte-identical full and partial restore.
  - Transport recovery key: shown at creation and never again; a device token gets 403 and a wrong password
    400 when asking for a new one; with the new key, `snapshots` and `restore --repo` on a `docker cp` of the
    storage (an agent that never enrolled) are byte-identical, and the replaced key fails. The folder is
    deleted and created again on the same directory: refused without a key and with a wrong one, taken over
    with the right one, the web UI lists the old snapshots and the next backup continues from them; the
    repository then has two key files. `secrets export-folder-keys` prints a key that opens it offline, and
    the server log holds no recovery key.
  - Prune and check: the server prunes and checks a new Transport folder by itself (the stack polls every
    5 seconds, `ASYNC_MAINTENANCE_POLL_SECONDS`); after two snapshots are forgotten, `prune` reclaims the
    space on the storage (measured with `du`) and a restore is still byte-identical; `check --read-data 100`
    passes, then fails with exit code 1 after 16 bytes of a pack file are overwritten; the server shows both
    results. `run` prunes and checks the end-to-end folder and reports it.
  - End-to-end Backup: init-encryption, no plaintext on storage, unlock with the recovery key on the second
    device, restore, and a backup from that device.
  - `run` reacting to `folder.changed`, to its file watcher and to `config.changed`.
  - A third agent from the image, enrolled from `ASYNC_ENROLL_CODE`, syncing into its `/data` mount.
  - Revocation: commands fail, the running agent exits, and the server closed its hub connection.
- With `--server-container` it inspects the storage with `docker exec`.

## Agent service and control channel (M3)

The sync agent runs in the background as a service of the OS, and a local control channel lets the CLI and the
desktop app (see "Desktop app (M3-2)") see and steer it.

**Where it lives.** The host is a mode of `async-cli` (`async-cli service run`), with the logic in the library
`ASync.Agent`, not a separate executable:
- one program to install and update: the service runs exactly the CLI that installed it
  (`ServiceInstaller.CurrentProgram`: the apphost, or `dotnet async-cli.dll`), so the CLI and the agent are never
  different versions;
- the desktop app (M3-2) can reference `ASync.Agent` too, to run the same `AgentRuntime` or install the service;
  `ASync.Agent.Control` is the only part it needs to talk to one.

**Processes.** `AgentRuntime` is the agent process around `SyncAgent`, used by `async-cli run` (foreground, console
logs) and `async-cli service run`:
- `Start()` takes the config directory's `AgentLock` and opens the control channel. A channel that cannot be opened is
  logged and the agent runs without it; the lock still keeps the CLI from syncing next to it.
- `RunAsync()` signs the device in and runs `SyncAgent`. As a service (`WaitForIdentity`) it does not exit without an
  identity or after a revocation: it reports `NotEnrolled`/`Revoked`, polls `identity.json` every 5 seconds and starts
  by itself after `async-cli enroll` (or `forget` + `enroll`). A supervisor would only restart it into the same state.
  The foreground `run` keeps its old behaviour (enroll from the environment, exit 1 on revocation).

**Host** (`AgentHost.RunServiceAsync`, Generic Host with `DisableDefaults`):
- **systemd:** `AddSystemd()`, `Type=notify`. The runtime starts (lock, socket) in the hosted service's `StartAsync`,
  so READY=1 comes only after that, and a second agent fails before READY. Logs via `AddSystemdConsole` (journald
  priorities, no timestamps of its own).
- **Windows Service:** `AddWindowsService()` (`ASyncAgent`), logs to the Event Log (source "ASync Agent").
- **Everything else** (launchd, the Windows logon task, a terminal): a rolling file (`--log-file`, 10 MB × 5, written
  by a background thread; a full queue drops lines rather than block sync) or the console.
- Level Information (Microsoft.* and System.Net.Http at Warning); `--verbose` or `ASYNC_LOG_LEVEL` changes it.
  Shutdown timeout 45 s (systemd `TimeoutStopSec=60`). `AgentRuntime.DisposeAsync` and `ControlServer.DisposeAsync` are
  idempotent: the host disposes the singleton runtime, and `RunServiceAsync` disposes it again for the paths where the
  host never started (before this, every stop ended in an `ObjectDisposedException` and exit 1).

**Install** (`async-cli service install|uninstall|status [--system] [--run-as user] [--no-start] [--log-file]`,
`ServiceInstaller`; the unit, plist and task XML are pure functions with tests):

| | per user (default) | `--system` |
|---|---|---|
| Linux | `~/.config/systemd/user/async-agent.service`, `WantedBy=default.target`, `systemctl --user enable` + `restart`; hints at `loginctl enable-linger` | `/etc/systemd/system/async-agent.service`, `User=`, `RuntimeDirectory=async-agent` (0700) with `ASYNC_CONTROL_SOCKET=/run/async-agent/agent.sock`, after `network-online.target` |
| macOS | LaunchAgent `~/Library/LaunchAgents/ua.pp.chds.async.agent.plist`, `launchctl bootstrap gui/<uid>`, `KeepAlive` on failure, log in `~/Library/Logs/ASync` | LaunchDaemon with `UserName` |
| Windows | Task Scheduler task "ASync Agent" at logon, as the user (`InteractiveToken`, least privilege), through `conhost --headless` (no window), restarted on failure | Windows Service `ASyncAgent` (`sc.exe create`, LocalSystem, delayed auto-start, restart actions) |

Per user on Windows is a logon task, not a service: a service running as a user needs that user's password stored
with it, and the agent needs the user (DPAPI's CurrentUser keys, the user's own paths and mapped drives). `install`
restarts an agent that already runs, so re-installing after an update picks up the new binary.

**Single instance** (`AgentLock`): `agent.lock` in the config directory, held open with `FileShare.None` while the
agent runs. .NET turns that into `flock(LOCK_EX)` on Linux/macOS and a sharing lock on Windows; the OS drops it with
the process, so a crash leaves nothing stale. A second `run` or service fails with `AgentAlreadyRunningException`
(`service run` exits 2), `forget` refuses while it is held, and the routed commands below refuse to work in-process
next to an agent whose channel does not answer. One agent per config directory, not per user: the end-to-end test
runs two agents of one user. The phones' in-app agent (`AgentMode.InApp`) takes no lock: it is one per process by
construction, and iOS kills an app suspended while it holds a file lock in its app group's container (`0xDEAD10CC`; the
signed iOS build keeps the store there). The iOS app and its File Provider extension also turn off .NET's `flock` on every
FileStream (`System.IO.DisableFileLocking`, a runtime option in both projects and `AppContext.SetSwitch` in `Main`).

**Control channel** (`ASync.Agent.Control`):
- **Transport:** a Unix domain socket on Linux and macOS, `$XDG_RUNTIME_DIR/async/agent-<hash>.sock` (macOS: `$TMPDIR`;
  without either, e.g. in a container: `/tmp/async-<uid>/`, created 0700 and refused when it cannot be tightened,
  i.e. someone else owns it); the socket is 0600 in a 0700 directory. On Windows the named pipe `ASync.Agent.<hash>`,
  created with `PipeOptions.CurrentUserOnly` (the pipe's DACL allows only the current user) and `FirstPipeInstance`;
  the client uses `CurrentUserOnly` too, which checks that the server runs as the same user, so no other account can
  plant an impostor pipe. The system service's pipe allows SYSTEM and Administrators. `<hash>` is SHA-256 of the user
  name and the config directory's full path (trailing separators trimmed). `ASYNC_CONTROL_SOCKET` overrides the
  address; the agent writes the address it uses to `agent.endpoint` in the config directory and clients read that
  first, so they find an agent started with another environment (the system unit).
- **Protocol** (version 1): one JSON object per line each way, camelCase, string enums, nulls left out, at most 1 MiB
  a line, `System.Text.Json` source generation (`ControlJsonContext`; trimming- and AOT-safe for the app). Requests
  `{v, id, op, folderId?, path?, secret?, allowMassDelete?}` get one response `{v, id, ok, error?, message?, hello?,
  status?, results?}` each, in order. Operations:
  - `hello`: protocol and agent version, pid, mode, config directory (sent by `ControlClient` on connect);
  - `status`: state (NotEnrolled, Connecting, Connected, Reconnecting, Offline, Revoked, Stopping), device, problem, and
    per folder its settings, activity (Idle, Syncing, BackingUp, Maintenance, Paused), whether an E2E folder is
    locked here, progress `{files, totalFiles, bytes, totalBytes, currentFile, step}`, last result (with `conflicts`, the
    conflict copies the run made) and next run, and `alerts`: the open Overdue/Failing/CheckFailed/PruneFailed incidents
    of the folder on this device, which the agent reads from `GET /api/sync/folders/alerts` on start and every 5 minutes;
  - `sync` (a folder or all): waits for runs that start after the request and returns their results;
  - `pause`, `resume`, `set-path`: through the server's device settings, then a reload;
  - `unlock`: the secret is never logged; starts the backup that waited for it;
  - `enroll` (`server`, `code`, `name`, `platform`), `device-code` (`server`, `name`, `platform`; answers
    `enrollment {server, name, userCode, verificationUri, expiresAt}` and polls the server in the background, the status
    carrying `enrollment` until it is approved, or its `error` when denied or expired) and `forget` (stops the device's
    run, deletes the identity and its token, cancels a pending request): the desktop app enrolls and signs out through
    the agent, so the agent alone writes the identity and its secrets (Keychain items and DPAPI blobs belong to the
    program that made them). A saved identity ends the wait for one at once. `enroll` refuses while enrolled (`forget`
    first). The code is never logged;
  - `set-browsing` (`enabled`; task 17): whether the web UI may browse this device's folders, kept in
    `agent-settings.json`; the status's `browsing` shows it (see "Web UI: browsing a device's folders");
  - `folder-options`, `create-folder` (`newFolder`: a `DeviceCreateFolderRequest`; answers `folderId`, `message` and a
    Transport Backup folder's `recoveryKey`), `join-folder` (`folderId`, `path`, `direction`), `leave-folder` (`folderId`;
    task 18): the device adding folders itself, through the server's device endpoints, then a reload (see "Adding folders
    from the apps");
  - `logs` (`logQuery`: `{before?, after?, minLevel, source?, text?, limit}`): the agent's recent log lines, newest first,
    with the sources in memory and the capacity (`ActivityLog`: a ring of the last 5,000 lines, filled by
    `ActivityLogProvider`, which `AgentRuntime` adds to its `ILoggerFactory`, so it sees what the host's level filters
    let through). A line's source is the folder its `Name` argument names when the message quotes it (`"Docs": …`,
    the prefix then dropped), else the logger's category. The apps' **Log page** (`LogViewModel`, the log icon in the top bar) asks
    for the newest 300, follows with `after` once a second while open and not paused, pages back with `before`, and
    filters by level (one drop-down: Debug / Info / Warning / Error, each with the levels above it), source (exact: folders may differ only in case) and text;
    an exception's text is the line's `detail`, shown on demand;
  - `log-file` (`levels`): the log as one text, gzip (`DeviceLogReply`), for *Share log…* and the web UI's *Log…* (`LogExport`). It reads
    `AgentOptions.LogFile` and the files it rolled over, oldest first (they hold what came before a crash or a restart), else the ring. An
    entry is a line with a time and level plus the lines after it; unchecked levels are left out, Debug goes with Information. The newest
    4 million characters, at most 700 KB packed, so that as Base64 it fits a control message and a hub message (1 MB each). On iOS
    `AgentOptions.CrashReport` goes along with the errors. The phones write a log file for it (2 MB, two older ones: `Library/Logs/async.log`,
    Android's `no_backup/logs/async.log`), and the apps' own lines go through `IosLog` / `AndroidLog` (`HostLog`) to the
    console or logcat, that file **and** the Log page: use them, not `Console.WriteLine` or `Log.Info`; `Warn` for what went wrong. The ring starts with the
    file's newest 2000 entries from before the start (`AgentOptions.EarlierLog`, `LogExport.Earlier`). `ShareLogViewModel` ticks every level at first and warns while regular lines are ticked that they may contain
    names of files and folders; `IPlatformServices.ShareTextAsync` is the share sheet (Android: a FileProvider over `cache/shared` only)
    or a save dialog;
  - `subscribe`: the connection then carries only events: a full `status` first, then `folder` changes, `run-finished`
    with the result, progress twice a second while it moves, `status` on connection or folder-list changes. A
    subscriber that does not keep up loses its oldest events (bounded channel of 256) instead of slowing the agent.
- **Versioning:** within version 1 only optional fields and operations are added; clients ignore unknown fields and
  check `hello.protocol` before using newer operations. A request with a higher `v` is refused naming the agent's
  version, so an old agent tells a new app to update it. Errors come back as `{ok: false, error}`; the connection
  stays usable.
- **Authentication is the OS's access control, nothing more.** Only the user's own processes (and root or
  administrators, who can read the identity file anyway) can open the socket or pipe. Everything the channel can do,
  such a process can already do directly: read `identity.json` and the folder keys, sign in as the device, change the
  files being synced. A token or password on top would sit in a file readable by the same processes and protect
  nothing more. The channel never returns secrets (device key, folder keys, tokens), listens on no network address,
  and `unlock` only takes a secret in.

**CLI routing** (`ASync.Cli/Routed.cs`): `status`, `sync`, `pause`, `resume`, `set-path` and `unlock` first try the
agent of the config directory. If one answers, the command goes through it (same output and exit codes; `status` adds
each folder's activity, progress, last result and next run; `sync --progress` follows the event stream). If none runs,
the command works in-process as before. If the lock is held but the channel does not answer (another user, an agent
without a channel), it fails rather than sync next to the agent. `ASYNC_IN_PROCESS=1` skips the routing and that check
(for debugging). The other commands (`enroll`, `folders`, `snapshots`, `restore`, `prune`, `check`, `init-encryption`)
stay in-process: they don't sync plain folders, and the repository lock protects Backup folders.

**Tests:** `src/ASync.Tests/Agent`: the protocol over a real socket (or pipe) with a fake handler, endpoints and their
modes, a real `AgentRuntime` on its channel, the lock and a second agent, CLI routing and output, the unit, plist and
task rendering and quoting, the rolling log, secret formats and migration, progress. `scripts/smoke-agent-service.sh`
installs the real user unit on Linux against a throw-away stack (project `async-agent-smoke`, port 5191) and checks:
active after READY, status through the service, the first sync on start, a routed `sync`, a refused second `run`,
pause and resume, a watcher sync, journald lines, `systemctl --user restart` with a clean stop and a new pid, then
`service uninstall` leaving nothing behind (unit, process, socket, endpoint file) and the CLI in-process again. It
refuses to run when the user already has an `async-agent.service`, and removes its unit even when it fails half-way.

## App structure (every head)

The shared `ASync.App` holds the views, view models and the interfaces the heads implement; the heads hold only what
their platform needs.

**Navigation.** `ShellViewModel.Page` is the page the agent's status decides (service setup, enrollment, dashboard).
Everything opened over it is an **overlay** on one stack (`IOverlay`: `Push`, `Pop`, `Close`, `Open<T>`, `Current`):
*covers* (Settings, Log, Add folder) fill the page area in `ShellView`'s cover host, *dialogs*
(`IOverlay.IsDialog`: unlock, the folder picker, the ignore tree, the selection dialog, the `PanelDialog`s) sit over everything on a backdrop
in the dialog host. Pushing an overlay of a type already open replaces it; each overlay's `OnClosed` runs once when it
leaves (unsubscribing, clearing secrets). Back (Android's back button, Escape where a dialog has a Cancel button) pops
the top one, then clears the message banner.

**Shared helpers.** `BusyFlag.Run` sets a view model's busy flag around a request; `ShellViewModel.RunAsync` shows a
request's error in the banner, `TryAsync` returns it for a form or dialog to show beside its fields (enrollment,
unlock, settings); `AgentErrors.IsTransient` is the one filter of the errors an agent request may end with;
`ShellViewModel.Post` puts work on the UI thread; `LocalFolderViewModel.ChooseAsync` is the one local-folder chooser
(the folder cards and the New folder page). `SelectionViewModel` is the one selection dialog of Photos, Contacts and
Calendars folders (`ForPhotos`, `ForCollections`), each with its platform's words. `FolderViewModel` is split by job:
status and commands, `.Membership.cs` (local path, ignores, leaving), `.Conditions.cs`, `.Restore.cs`.

**Platform code.** What differs per platform is behind `IPlatformServices` (with default members for the theme and start
at login, which only the desktop overrides), `IStorageAccess` (Android's shared storage: volumes, what is out of reach,
document trees; `StorageVolumes` holds the generic path helpers), `IPhotoAccess`/`ICollectionAccess` (with their
platform's `PhotoTexts`) and `IBackgroundServices` (with its `BackgroundTexts`). Android's rules and words live in
`src/ASync.App.Android/Shared` (`PhoneStorage`, `AndroidTexts`, `PhoneBrowseScope`), iOS's in `src/ASync.App.iOS/Shared`;
both folders are plain C#, linked into `ASync.App.Tests`.

**Phone agent code, once.** Both phone heads run the agent in process: the head builds its `AgentRuntime` with its
platform's parts, and `InAppAgent` (`ASync.Agent`) runs it and runs every folder when the app comes to the front (once a
minute at most; at a cold start once the folder list is loaded). `LineLoggerProvider` hands log lines to logcat or the
console, `NoAgentService` stands in for the service manager, and `PairingLinkInbox` keeps an opened `async://pair` link
until the enrollment form shows.

**Checks without the workloads.** `scripts/check-android.sh` and `scripts/check-ios.sh` compile the phone heads' C# on
Linux against the platforms' reference assemblies (no app is built).

## Desktop app (M3-2)

`async-desktop` is what people use on Linux, Windows and macOS instead of `async-cli`. It is a **client of the agent**:
it shows and steers the agent service over the control channel and never syncs in-process, so syncing goes on with the
window closed or the app ended, and the CLI and the app always see the same agent.

**Projects.**
- `ASync.App` (shared with the iOS/Android heads of M4): `App` (Fluent theme with the ASync palette, the family's
  component styles, the view templates), `ViewModels/` (CommunityToolkit.Mvvm source generators), `Views/` (compiled
  bindings), `Theme/Tokens.axaml` + `Theme/Controls.axaml`, `Services/`. Nothing desktop-only: what differs per platform
  is behind `IAgentConnector`/`IAgentSession` (the agent: `ControlAgentConnector` over `ASync.Agent.Control` here; a
  mobile head can hand in an agent running in its own process), `IAgentServiceManager` (install/start the service) and
  `IPlatformServices` (machine name, platform, open a URL or a folder, the folder picker, notifications, theme, start at
  login). Opening and picking go through Avalonia's `Launcher` and `StorageProvider`, which exist on mobile too.
- `ASync.App.Desktop` (`async-desktop`): `Program` (arguments; `service run` → `AgentHost.RunServiceAsync`, exactly
  what `async-cli service run` does), `DesktopApp` (window, tray, lifetime), `DesktopPlatform`, `DesktopAgentService`
  (`ServiceInstaller` with this program: the unit/plist/task runs `async-desktop --config <dir> service run`),
  `StartAtLogin`, `SingleInstance`, `TrayIcons`, `TraySupport`, `Automation`, and since M3-3 `VelopackUpdates`
  (`IUpdateService`) and `Uninstaller` (see "Installers and updates (M3-3)").

**Pages** (`ShellViewModel` routes the agent's status to one):
- *No agent* → `ServiceSetupViewModel`: "Install and start the agent" (per-user service, same code as `async-cli service
  install`). An installed service that is stopped is started once without asking; if that fails, a Start button.
  `AgentServiceState.Running` (the service manager says it runs, or the config directory's agent lock is held: an
  `async-cli run` in a terminal) shows "Connecting…" and keeps trying.
- *NotEnrolled* → `EnrollViewModel`: server address (`https://` added when missing), device name (the machine name),
  then either a code (a pasted `async://pair?s=…&c=…` link fills both fields) or "Approve in the browser" (the
  device-code flow: shows the code, opens the approval page, the agent polls; Cancel = `forget`). Errors appear next to
  the form; the last server is remembered.
- *Enrolled* → `DashboardViewModel`: device, account and server, connection state and problem, Sync all, Pause/Resume
  all; a card per folder (`FolderViewModel`), laid out like the web's folder rows (task C6): the type pill in the web's
  words with the encryption ("Backup · 🔒 End-to-end", `Format.FolderPill`) and one state pill (the web's `StatusPill`:
  Syncing, Backing up, Paused, Locked, Not set up yet, ⚠ and the alert's name…), the place (local path, a Mirror's
  direction, or what a phone backup holds and its counts), live progress, one status line (last run · result · next
  run), the conditions and ignore summaries and the notices. The **main actions** stay on the card (Sync/Back up now,
  Open folder, Photos…/Contacts…/Calendars…, or the one that unblocks it: Unlock…, Set up encryption…, Choose folder…);
  the rest is in the **⋯ menu**, built from `FolderViewModel.MoreActions` (label + command: Pause/Resume, Change
  folder…, Ignored here…, Restore…, Conditions…, Stop syncing here…), so tests and the automation use it without opening
  the flyout. Choose folder… and Change folder… are the same command (native folder picker → `set-path`). One *Add
  folder…* above the cards opens `AddFolderViewModel` over the page (see "Adding folders from the apps").
- **Dialogs over a card or the settings** (`PanelDialog`, one `PanelDialogView`): *Stop syncing here*, *Conditions*,
  *Restore* and *Sign out* keep their flags and commands on their view models (`ConfirmingLeave`, `EditingConditions`,
  `ChoosingRestore`, `ConfirmingSignOut`); setting a flag pushes a `PanelDialog` on the overlay stack, and closing it
  (Escape, Back, Cancel) clears the flag.
- `UnlockViewModel` (a dialog): passphrase or recovery key in a masked text box; the secret goes only to the agent's
  `unlock`, the field is cleared as soon as it is sent, and nothing logs it.
- `UpdatesViewModel` (M3-3): the update banner over the page and the update lines of the settings' *This app* card
  (desktops only).
- `SettingsViewModel` (over the page): start at login, notifications, updates (desktops), theme (light/dark/system,
  applied at once), "Allow browsing folders from the web" (the agent's `set-browsing`, task 17), versions of the app and
  the agent, About with the one GitHub link, and *Sign out of this device* (a dialog, then `forget`). The web UI opens
  from the top bar and the tray only.
- The shell reconnects when the agent goes away ("The agent stopped", tray: problem) and refreshes "5 min ago" every
  30 seconds. All state changes happen on the UI thread (the loop is started there and awaits continue there).

**Tray** (`TrayIcon` with a `NativeMenu`): icons drawn at start-up (`TrayIcons`: the logo plus a dot in the light
palette's Success, white/fuchsia or Danger; the menu itself is the OS's and takes no theme) for ok, syncing and problem (agent missing or not enrolled, offline, revoked, a failed run, a server alert, a
locked folder); the tooltip says which. Menu: Sync now (with run conditions set: the window opens on the choice of which
to ignore), Pause all/Resume all, Open ASync, Open the web UI, Quit
ASync. Closing the window hides it while a tray host exists (on Linux a StatusNotifierWatcher on the session bus,
checked with `gdbus`; `ASYNC_APP_TRAY=0/1` overrides); without one, closing ends the app. Quit ends the app, never the
agent.

**Notifications** (`ShellViewModel.OnRunFinished`, setting *Notify me…*): when a folder starts failing (once per
failure streak, not on every retry), when it works again, and when a run made conflict copies (the agent now counts
them: `FolderRunResult.Conflicts`). Linux: `notify-send`; macOS: `osascript`; Windows: a WinRT toast through
PowerShell, sent with the app id Setup.exe gave the Start-menu shortcut (`ua.pp.chds.async`, read from Velopack's
locator), so it shows under "ASync"; a copy not installed by Setup.exe falls back to PowerShell's id.

**Single instance** (`SingleInstance`): `app.lock` in the config directory (`FileShare.None`, dropped by the OS with
the process); a second start sends `show` to the first over `app-<hash>.sock` next to the agent's socket (0600, in the
0700 runtime directory) or the pipe `ASync.App.<hash>` (current user only) and exits; started with a link, it sends
`open <link>`.

**Pairing links** (`async://pair`): the OS starts `async-desktop <link>` (macOS: a protocol activation of the running app);
`PairingLinkInbox` keeps it until the enrollment form shows, as on phones. `DesktopOptions.Parse` stops at the link: it
comes from outside, so nothing after it may count as an argument. Who registers the scheme: the .deb/.rpm desktop entry
(`MimeType`), the macOS `Info.plist`, and for Setup.exe and the AppImage the app itself at start (`LinkHandler`:
`HKCU\Software\Classes\async`, or a hidden entry in `~/.local/share/applications` plus `xdg-mime default`), only for an
installed copy with the default config directory. `Uninstaller` removes it.

**Start at login** (`StartAtLogin`, only the app; the agent service starts by itself): `~/.config/autostart/
ua.pp.chds.async.desktop`, the LaunchAgent `ua.pp.chds.async.app`, or `HKCU\…\Run\ASync`, each starting
`async-desktop --config <dir> --minimized` (into the tray).

**Settings** of the app itself (`AppSettings`: theme, notifications, last server) live in `app-settings.json` in the
config directory; everything about folders stays on the server.

**Look:** the web UI's tokens (`index.css`) as theme dictionaries in `Theme/Tokens.axaml` (`Bg`, `Surface`,
`BorderBrush`, `BorderHover`, `Text`, `TextMuted`, `Placeholder`, `InputBg`, `Accent`…, the `*Faint`/`*Line` mixes
written out with alpha, `Shadow` as `BoxShadows`); Fluent's text-box keys are `StaticResource` aliases of the tokens
inside each theme dictionary, so they follow the theme. The family's components are style classes in
`Theme/Controls.axaml`, and views use them instead of inline styles:
`Border.card`, `Border.dialog` (a card with the shadow: every dialog), `Border.pill.success|warning|danger|accent`,
`Border.notice` (warning) `.error` / `.info`, `Border.banner(.error)` (the strips under the top bar),
`StackPanel.footer` (a dialog's or form's buttons, Cancel then the primary, bottom right), `Button` (primary),
`.secondary`, `.danger`, `.small`, `.link`, `.icon`, `RadioButton.tab` / `.type` (the web form's tabs and type cards),
`TextBlock.h1|h2|h3|muted|small|label|mono`; every `TextBlock` wraps. **Explanations** (how a setting works, what a state
means) sit behind an ⓘ, `Controls/InfoButton` (`Text`; a tap or click shows it in a `FlyoutPresenter.info` card that never
scrolls; it hides itself while `Text` is empty), next to the label (`WrapPanel.label-row`), checkbox, heading or pill they
explain. What needs doing (a problem, a missing permission, a lock reason, a one-time recovery key) stays visible text.
**Lists to pick from** are dialogs of their own, the list filling them: `LocalFolderView`, `IgnoreView`, and `SelectionListView`
(`SelectionListViewModel`: the albums, accounts or calendars of a `SelectionView`, over it; ticks change the owner's choices,
Cancel or Back puts back what was ticked, Done keeps it; *Chosen …* in `SelectionView` opens it at once when nothing is ticked).
**Dashboard:** *Sync all* and *Pause all* are top-bar icons (`ShowsDashboard`); the device card is name, state and account; a
folder card's path (`Button.plain` around `TextBlock.place`) is one line until tapped (`ShowFullPlace`); the phones' background
prompt is a slim `Border.notice.info` (title, ⓘ, *Allow*, ✕). *Add folder*'s type cards show only their names, the chosen type's
blurb once under them (`TypeBlurb`). **Settings → Permissions** (phones; `PermissionsViewModel`, one per shell, null on desktops)
lists everything ASync may ask for as compact `PermissionRow`s: title, status pill, ⓘ with the details, a one-line brief ("Allow this
to back up your contacts.") and one button that asks the system, then (once asked and still refused) opens the system settings,
and with partial access leads to full access; a note under the brief says what needs doing (a maker's extra step, Low Power Mode).
Rows: background work (`BackgroundViewModel`: Android's battery optimisation, iOS's Background App Refresh with notifications; a
secondary *Battery settings* / *iOS Settings* button stays once allowed), All files access (`StorageViewModel`, Android), photos and
videos (`IPhotoAccess`), Android's photo location (shown once photos may be read), contacts and calendars (`ICollectionAccess`),
adding them back for a restore where that is a permission of its own (`ICollectionAccess.AsksWriteSeparately`: Android), and the
platform's on/off switches, `IPlatformServices.SystemPermissions` (`SystemPermission` = id, title, brief, info and an
`IPermissionSwitch`): on Android notifications (POST_NOTIFICATIONS), background data with Data Saver on
(`RestrictBackgroundStatus`; the "Unrestricted data" page) and keeping permissions while unused (Android 11+,
`IsAutoRevokeWhitelisted`; the app's page) in `AndroidPermissions.cs`; on iOS the local network (`IosLocalNetwork`: iOS has no
call that reads it, so a probe advertises and browses the Bonjour service `_asyncprobe._tcp`, listed in NSBonjourServices: found =
allowed, DNS error -65570 = refused; the first probe asks, so it runs only from *Allow*, later ones quietly on each return to the
app). The point: allow everything at once on the phone, then set up folders, albums and accounts in the web UI. *Background sync*
below keeps only wake-ups and the reminder. Icons are one set (Material Design Icons, filled)
as `*Glyph` geometries in `Tokens.axaml`, drawn with `PathIcon` at 16 px. Inter from `Avalonia.Fonts.Inter`. Layouts use
`WrapPanel`s, a `ContainerQuery` (a card's actions go under its title below 560 px) and fit a 360-pixel-wide window
(tested headless), since the shared views run on phones.

**Wording** shared with the web UI lives in `Services/Text.cs` (`Format`): modes and kinds (`Mode`, `FolderType`,
`FolderPill`), encryption, storage types, alert names and tones, sizes and times, taken from the web's
`utils/folders.ts`, `utils/alerts.ts`, `utils/storage.ts` and `StatusPill`. Change both together.

**Automation (tests only):** with `ASYNC_APP_AUTOMATION=<socket>` the app accepts line commands (state, type into or
click a named control, a button of a folder card, a tray menu item, the folder picker's answer, screenshot, resize,
theme, close, quit). `scripts/smoke-desktop.sh` drives the real app with it; nothing listens without the variable.

**Tests:** `ASync.App.Tests`: the shell, pages and folders against a fake agent (connection loop, service install and
start, enroll by code, pasted links and the device-code flow, progress, state pills, alerts, tray state, notifications
once per failure, pause all, the folder picker, unlock never keeping the secret, settings, sign out), the desktop head's
pure parts (arguments, autostart files, toast escaping), and the views in Avalonia.Headless (controls wired to commands,
the masked secret, no horizontal overflow at 360 px, the palette per theme). `scripts/smoke-desktop.sh` runs the
published app on Xvfb with a private D-Bus session and logging stand-ins for `xdg-open` and `notify-send` (nothing
reaches the real desktop) against a throw-away stack (project `async-desktop-smoke`, port 5192): install the service
from the app, device code (shown, approval page opened, cancelled), enroll by code, a folder attached in the web UI
appears live, change its local folder, sync with live progress, pause/resume (card and tray), a failing folder and its
notification, unlock an end-to-end folder set up by an `async-cli` device (a wrong passphrase first; the passphrase in
no log), open folder and web UI, start at login, close to tray, one instance, Quit leaving the agent running, sign out,
then a device-code enrollment approved through the API. `SCREENSHOTS=docs/screenshots` also saves every screen in light
and dark (`desktop-*.png`).

## Installers and updates (M3-3)

Every version tag builds the desktop app (`async-desktop`, which is also the agent service) and `async-cli` for
Windows x64/ARM64, macOS ARM64 and Linux x64/ARM64 into a published GitHub Release. One script does a target:
`scripts/package.sh <rid>` (bash; Git Bash on Windows), driven by CI's `package` matrix (see "Packaging and CI").

**Publishing:** self-contained, ReadyToRun, not trimmed. ReadyToRun precompiles: an `async-cli` command starts in
~70 ms instead of ~110 ms and the app's window comes up sooner, for 15–30 % more size (desktop 107 → 124 MB unpacked,
the CLI file 82 → 113 MB; the archives and packages are ~50–57 MB). Trimming is off: only the control protocol and the
app's settings use JSON source generation; the client library (identity, sync state, the server API) and the engine
still serialize by reflection (34 trim warnings when the CLI was trimmed), and Avalonia's XAML loading needs care too,
so a trimmed build could break at run time in ways only the platforms we cannot test would show. `async-cli` is one
single file (`PublishSingleFile`, not compressed: decompressing would cost every start); the desktop app is a folder
(Velopack's deltas work per file, and Avalonia's native libraries sit next to it). No `.pdb` files are shipped.

**What each OS gets** (Velopack 1.2.161: `Velopack` package in the app, `vpk` as a local dotnet tool in
`.config/dotnet-tools.json`; nfpm for .deb/.rpm):

| | installer (updates itself) | also |
|---|---|---|
| Windows | `ASync.Desktop-<rid>-Setup.exe`: per user, `%LocalAppData%\ASync.Desktop\current\`, Start-menu and desktop shortcuts with the app id `ua.pp.chds.async` (`vpk --aumid`; toasts show under ASync); `-Portable.zip` | — |
| macOS | `ASync-<version>-osx-arm64.dmg` (the .app and an Applications link), `ASync.Desktop-osx-arm64-Setup.pkg` (to /Applications or ~/Applications) | `-Portable.zip` |
| Linux | `ASync.Desktop-<rid>.AppImage` | `async-desktop` .deb/.rpm (no self-update) |
| all | — | `async-cli-<version>-<rid>.tar.gz`/`.zip`; on Linux `async-cli` .deb/.rpm |

The pack id is `ASync.Desktop` (not `ASync`: Velopack's Windows install folder would be `%LocalAppData%\ASync`, where the
agent's log folder already lives). Each target is its own Velopack channel named after the rid (`linux-x64`, …), built
into the package, so an installed app reads only its own `releases.<rid>.json`.

**macOS bundle** (`packaging/macos`): `package.sh` builds `ASync.app` itself (publish output in `Contents/MacOS`, the
icon in `Contents/Resources`, `Info.plist` with `CFBundleIdentifier` `ua.pp.chds.async` and the version) and hands the
.app to `vpk pack`, which adds its updater. `LSUIElement`: ASync is a menu-bar app (the tray icon) without a Dock icon or
app menu, like other sync clients; the window opens from the menu bar. The agent's LaunchAgent (`ua.pp.chds.async.agent`)
and start at login (`ua.pp.chds.async.app`) run `/Applications/ASync.app/Contents/MacOS/async-desktop`, which stays the
same path across updates. `entitlements.plist` (JIT, unsigned executable memory, library validation off) is for the
hardened runtime once it is signed.

**Linux packages** (`packaging/linux`): the .deb/.rpm install `/opt/async-desktop/` (`/usr/bin/async-desktop` links to
it), the desktop entry `ua.pp.chds.async.desktop`, hicolor icons, and the user unit `/usr/lib/systemd/user/
async-agent.service` (`ExecStart=/opt/async-desktop/async-desktop service run`, otherwise the unit `ServiceInstaller`
writes). Installing enables it for nobody. The app's per-user install enables the packaged unit instead of writing its
own when it would say the same (this program, the default config directory, no extra options:
`ServiceInstaller.UsesPackagedUnit`), so the package owns the file. `async-cli` is `/usr/bin/async-cli`. Both packages
share two maintainer scripts (the program path filled in by `package.sh`):
- `postinstall.sh`: refreshes menus and icons; for every logged-in user whose `async-agent.service` runs this program,
  `systemctl --user -M <user>@ daemon-reload` and `try-restart`, so an upgrade restarts running agents on the new version.
- `preremove.sh` (only on removal, not on upgrade): stops and disables that service for logged-in users, then in every
  home removes the user unit that runs this program, the dangling or packaged-unit enablement links and the app's
  autostart entry. Config directories stay.
Dependencies: ICU (`libicuNN` alternatives on Debian, `libicu` on RPM systems) and fontconfig for the app.

**AppImage and the agent service:** a process in an AppImage runs from a temporary mount (`/tmp/.mount_…`), gone when
it exits. `ServiceInstaller.CurrentProgram()` returns `$APPIMAGE` when the process lives under `$APPDIR`, so the unit,
start at login and the update's restart all run the AppImage file, which Velopack replaces in place.

**Update flow** (`IUpdateService` in `ASync.App`, `VelopackUpdates` in the desktop head; `UpdatesViewModel`):
1. `Program.Main` runs `VelopackApp.Build()` first (not for `service run`): Velopack's install/update/uninstall hooks run
   there and exit; `SetAutoApplyOnStartup(false)`, so a downloaded update is never applied by itself.
2. The feed: `ASYNC_UPDATE_URL`, else `updateFeed` in `app-settings.json`, else `https://github.com/jncchds/ASync`
   (Velopack's `GithubSource`, published releases only, no token: 60 requests an hour per IP is plenty for a daily
   check). A GitHub repository URL uses that source, another URL `SimpleWebSource`, a folder `SimpleFileSource` (the
   smoke test). A copy Velopack did not install (a .deb/.rpm in `/opt/async-desktop`, a development build) has no self-
   update; Settings says why.
3. The app checks 5 s after start and every 24 h (`AppSettings.CheckForUpdates`, *Settings → Updates*, on by default;
   *Check now* works when it is off). A newer version: a banner over the page, *Update to ASync X…* in the tray menu
   (opens the window), the tray tooltip, a notification once per version, and the Updates card in Settings. *Later*
   hides the banner for that version until the next start.
4. *Install and restart* (the person's consent; nothing else installs): download (progress bar), then wait while any
   folder is syncing, backing up or in maintenance ("Waiting for Docs to finish syncing…", with *Don't wait*), then stop
   the agent service (`IAgentServiceManager.StopAsync`: `systemctl --user stop`, `launchctl bootout`, `schtasks /End`)
   and wait up to 30 s for its control channel to close, then `UpdateManager.WaitExitThenApplyUpdates(…, restart: true,
   ["--config", dir, "--after-update"])` and exit. Velopack replaces the program (Windows locks running files, hence the
   stop) and starts the app again.
5. The restarted app finds the service installed but stopped and starts it (the existing start-once rule), so the agent
   runs the new binary; with `--after-update` it says "ASync was updated to X; the agent runs it too" (or names the
   other version, when the agent is another program such as an `async-cli` service). A failure before the stop leaves
   the agent alone; after it, the app starts the agent again and offers to retry.
A stopped agent cancels a running transfer; uploads and downloads resume from their parts on the next start.

**Uninstall** (`Uninstaller`): removes the agent service only when its definition runs this program
(`ServiceInstaller.DefinitionAsync` + `Runs`), start at login and the `async://` link handler; with `--remove-data` it first signs the device out
through the agent (which alone can delete its Keychain items and DPAPI blobs), then deletes the config directory and the
agent's log folder. Windows runs it from Velopack's uninstall hook (`OnBeforeUninstallFastCallback`, data kept). macOS and
the AppImage have no uninstaller: `async-desktop uninstall [--remove-data]`, then delete the app (README). The .deb/.rpm
use `preremove.sh`.

**async-cli updates:** no `async-cli update`. The CLI is updated by what installed it: the package manager (.deb/.rpm,
whose post-install restarts its services), the Docker image, or by hand for the archive (replace the file, `service
install` again restarts the service). A self-updating CLI would need its own download, verification and replace-while-
running code for the archive case only; headless machines usually have a package manager or Docker.

**Signing** (off until the secrets exist; the builds are unsigned now): Windows Authenticode through `vpk --signParams`
(signtool, a .pfx from `WINDOWS_CERTIFICATE`); macOS Developer ID (`--signAppIdentity` with the entitlements,
`--signInstallIdentity` for the .pkg) and notarization (`--notaryProfile`, a `notarytool` profile made from `APPLE_ID`,
`APPLE_TEAM_ID`, `APPLE_APP_PASSWORD`) in a temporary keychain; the .dmg is signed, notarized and stapled too.

**Icons:** `packaging/icons` (PNG 16–1024, `async.ico`, `async.icns`), drawn by `scripts/render-icons.cs` (SkiaSharp)
from the same logo as `TrayIcons`; `async.ico` is also the Windows exe's icon.

**Tests:** `PackagingTests` (the AppImage program, the packaged unit against `packaging/linux/async-agent.service`,
`Runs`), `UpdatesTests` (check, notify once, off/on, unavailable, install with and without waiting for a sync, failures,
*Later*, the after-update message, the feed choice, arguments, the toast's app id) and a headless view test of the
banner and the Settings card at 360 px. On Linux: `scripts/smoke-packages.sh` installs the .deb on Debian 13 and the
.rpm on Fedora 43 in containers (files, links, `desktop-file-validate`, `systemd-analyze verify --user`, the agent
starts and stops cleanly, reinstall keeps users' setups, removal cleans two users' units, links and autostart entries
and keeps their config); CI runs it for linux-x64. `scripts/smoke-update.sh` builds versions A and B, runs A's AppImage
under Xvfb with B's release folder as the feed, installs the agent from the app (the unit runs the AppImage file), finds
B (banner, tray, Settings), installs it, and checks the app and the agent both run B (a new agent process), then
`uninstall` and `uninstall --remove-data`.

## Local file trees (M4-1)

What a device syncs or backs up is an `ILocalTree` (`ASync.Engine/Local/LocalTree.cs`), not a directory path, so the same
`FolderSyncer`, `BackupRunner` and `BackupJob` work on Android's Storage Access Framework, where folders are content URIs
and files are reached through a documents provider. The engine format is unchanged: only where the bytes come from.

- **Shape:** paths relative to the tree's root with `/` (`""` is the root), always through `StoragePath.Normalize`.
  `List(dir)` (entries: name, kind file/directory/symlink, size, modified in Unix ms, link target, Unix mode), `Stat`,
  `OpenRead`, `OpenAppend` (creates the file and its parents; how partial downloads continue), `Move(from, to, overwrite)`
  (creates the target's parents), `DeleteFile`, `DeleteDirectory`, `TrySetModified` with `CanSetModified`, `Exists`,
  `Location` (for messages), `Name` (the default snapshot source) and `FileSystemPath` (for the file watcher; null when
  the tree is not on a file system). A directory that cannot be listed throws (`UnauthorizedAccessException`,
  `DirectoryNotFoundException`): it must never look empty, or a sync would delete its files elsewhere.
- **Implementations:** `FileSystemTree` (desktop, CLI: exactly the old behaviour; symlinks reported, never followed),
  `SafTree` in the Android head, and `GuardedTree` (Engine, BCL): another tree behind a `blocked` check asked on every
  call (while it answers a reason: `Exists()` false, `UnavailableReason` that reason, every other call
  `UnauthorizedAccessException`) and with `hidden` paths it never lists or writes; Android's real paths are a
  `FileSystemTree` inside one ("Android: All files access"). `ILocalTreeFactory` opens a folder's local path
  (`FileSystemTreeFactory`, or `AndroidTreeFactory`: content URIs → `SafTree`, shared-storage paths → guarded
  `FileSystemTree`, the app's own paths → `FileSystemTree`), validates a new one (`set-path`) and tells whether two
  locations are the same directory (`SamePlace`). `SyncAgent.LocalTrees`/`AgentOptions.LocalTrees` choose it.
- **Optional members** (default interface members, so other trees are unchanged): `UnavailableReason` (shown by the
  syncer and the backup instead of "does not exist" when the root is unusable, and when a listing is refused mid-run),
  `Watchable` (whether the agent puts a `FileSystemWatcher` on `FileSystemPath`; default: when there is one).
- **A folder moving between two spellings of one place** (a document tree and its real path): `SyncState.Location`
  records the tree's `Location` the state was made at; a run at another location asks `SyncOptions.SamePlace`
  (`ILocalTreeFactory.SamePlace`), and when it is the same place carries the state over (`FolderSyncer.Rebase`: an entry's
  local time is taken from the new tree where the size is equal and the time differs by under 2 s, since APIs round
  differently and FAT keeps 2-second times). Without that, every file would look locally changed and TwoWay would
  upload all of them again (tested: `GuardedTreeTests`).
- **Changes in the syncer:** the local trash's age comes from its directory's name (the deletion time it is named after),
  else its modification time, not the creation time (trees do not all have one); a tree that cannot set modification
  times keeps the download's own time, which the sync state records, so nothing looks changed on the next run (tested:
  `LocalTreeTests.TwoWay_OnATreeWithoutModificationTimes_DoesNotSeeFalseChanges`).
- **Contract tests:** `src/ASync.Tests/Local/LocalTreeContract.cs` is plain C# (no test framework): xUnit runs it against
  `FileSystemTree`, and the Android app links the same file and runs it against `SafTree` on a device (automation command
  `selftest`, in `scripts/smoke-android.sh`).
- **Restores** still write to a directory (`RestoreRunner`): restoring into a SAF tree is not needed yet (the CLI and the
  web UI restore; on the phone, files and directories are copied out of a snapshot in the Files app: "Android documents provider").

## Android app (M4-1)

`src/ASync.App.Android` (net10.0-android, API 26+, application id `ua.pp.chds.async`) is the Avalonia Android head of the
shared `ASync.App`. M4-1 is the foreground app: enroll, show and sync folders while it runs. Background work (WorkManager,
a foreground service while transfers run, run conditions) and UnifiedPush came with M4-2 ("Android background work");
photo and video backups with task 19 ("Extra data sources"); contacts and calendars are next. It is not in `ASync.slnx`
(the `android` workload would be needed for every build): `scripts/package-android.sh` or
`dotnet build src/ASync.App.Android`.

**The agent runs in the app's process** (`AndroidAgent`): the same `AgentRuntime` as the desktop service, created once per
process by `AndroidApplication.OnCreate`, with `AgentOptions.ControlChannel = false` (no socket: nothing outside the
process talks to it), `WaitForIdentity`, the Keystore protector and device keys, and `AndroidTreeFactory`. The shared view
models reach it through `InProcessAgentConnector` (`ASync.App/Services/InProcessAgent.cs`): an `IAgentConnector` over the
runtime's `IControlHandler` and its `ControlEventHub` (the hub `ControlServer` now uses for its `subscribe` connections
too). It behaves like the control channel: the same refusals of missing fields, every error as a `ControlException` with
the agent's message, cancellation as cancellation, a status first then the events, the stream ending when the agent stops
(`ControlEventHub.Complete`), a slow subscriber losing its oldest events. Several sessions may be open at once; none owns
the agent. That is what the next tasks plug into: a foreground service or WorkManager job calls `AndroidAgent.EnsureStarted`
and `Runtime.SyncAsync`, the UI keeps its own session. A device run that throws (a key gone from the Keystore, say) no
longer ends a waiting agent: it is retried after `RestartDelay` (30 s) or when the identity changes, its message as the
status's problem (on the desktop a service manager restarted the process instead).

**Device identity:**
- `IDeviceKeyStore` (`ASync.Client.Core/DeviceKeys.cs`) makes the key of a new enrollment and signs challenges;
  `AsyncApiClient.DeviceKeys` uses it. `SoftwareDeviceKeys` is the PKCS#8 key as before. `KeystoreDeviceKeys` generates
  an EC P-256 key in the Android Keystore (`KeyGenParameterSpec`, SIGN, SHA-256 only, StrongBox when the phone has one,
  else the TEE; the emulator's Keystore is software), never exportable. The identity's `PrivateKey` then holds only
  `androidkeystore:<alias>`; the store writes it as `ref:androidkeystore:<alias>`. A key the keystore does not own (an
  identity from before) still signs in memory.
- Java's `SHA256withECDSA` returns DER; the server checks IEEE P1363 (`DeviceAuthMessage` signatures, "Device
  provisioning"). `EcdsaSignatures.DerToP1363` converts (strict: one SEQUENCE of two positive INTEGERs no longer than the
  field, minimal lengths), unit-tested against .NET's own DER signatures and malformed input.
- Sign-out (`forget`) and a replaced revoked identity delete the Keystore key; a failed enrollment deletes the key it made.
- **The store is sealed:** `KeystoreSecretProtector` keeps an AES-256-GCM key in the Keystore (non-exportable) and writes
  `androidks:<id>:base64(IV ‖ ciphertext ‖ tag)` with the id as associated data. `ISecretProtector.SealsFiles` makes
  `FileClientStore` seal whole files with it (identity.json, token.json), not only the secrets in them, and
  `TryUnprotect` lets a platform protector read its own format; files written another way are read and rewritten sealed.
  The unlocked keys of end-to-end folders go through it as before (`keys/<folder>.key`). The store lives in the app's
  private files (`files/async`); `allowBackup` is off.

**Phones never need their browser** (since M4-2's follow-up): the web UI is for a computer, and everything done on the
phone is in the app. `IPlatformServices.OffersWebUi` is false on Android: no web UI buttons, texts point to "the web UI on
your computer", and the device-code flow does not open the phone's browser but shows the code with where to approve it.
A new end-to-end folder is set up in the app: control op `init-encryption` (`folderId`, `secret`; the answer's
`RecoveryKey`), the same `RepositoryAccess.InitializeEndToEndAsync` as `async-cli init-encryption`; `FolderStatusDto.NeedsSetup`
(end-to-end, repository not ready) shows *Set up encryption…* instead of *Unlock…*, and the unlock dialog's setup mode asks
for the passphrase twice (at least 8 characters) and shows the recovery key once (selectable, not kept). The smoke test sets
one up on the phone, backs it up, and has `async-cli` unlock it with that passphrase and restore it byte for byte.

**Enrollment** (the shared `EnrollViewModel`): server and code, a pasted `async://pair` link, an *opened* one (the activity's
intent filter for `async://pair`; `MainActivity` hands it to `EnrollViewModel.ApplyLink`), *Scan the QR code*
(`IPlatformServices.ScanQrCode`, shown when the platform has a camera: `QrScanActivity` decodes the camera's preview frames
with ZXing.Net, no Google Play services; the old `android.hardware.Camera` API, on every version without AndroidX camera
libraries) which enrolls at once, and the device-code flow. Plain `http://` servers work (`usesCleartextTraffic`, as the
desktop allows them).

**Folders on SAF:** *Choose folder…* opens ACTION_OPEN_DOCUMENT_TREE (`AndroidPlatform.PickFolderAsync`), takes the
persisted read/write permission and releases the replaced folder's; the local path stored on the server is the tree's
content URI, shown as "Internal storage › Sync" (`IPlatformServices.DisplayPath`). `SafTree` resolves paths name by name
through `DocumentsContract` (child queries; a small id cache dropped on any miss), opens files as file descriptors
(`FileStream` over the `ParcelFileDescriptor`), creates directories and files, renames and moves (`moveDocument`; copy and
delete where a provider cannot move), deletes. SAF limits and how they are handled:
- modification times cannot be set through SAF: `TrySetModified` tries `futimens` on the descriptor once, checks it
  stuck, and otherwise says so (`CanSetModified` false); see "Local file trees" for why the sync does not mind;
- a provider renaming a file on create or rename (FAT rules turn `:`, `?`… into `_`; " (1)" on clashes) is detected and that
  file fails with an `IOException` instead of landing under another name;
- no file-change events: such folders sync on their interval and on *Sync now* (a `ContentObserver` could come later);
- Android changes a new file's modification time a few seconds after it was closed (seen on the emulator: the media
  scanner/FUSE layer). A run in between uploads the file, and the next run sees it "changed" and uploads it again: same
  content, one more version on the server, nothing lost. Closed in M4-2 by a settle time: files modified in the last
  10 seconds wait for the next run ("Android background work");
- a revoked permission or a deleted folder makes `Exists()` false: the run fails with "Choose the folder again".

SAF cannot reach a volume's root, Download or Android/… on Android 11+ (the picker refuses them "to protect your
privacy"): with "All files access" folders can use real paths instead (next section).

### Android: All files access (real paths)

Decided (task 16): do what FolderSync, Solid Explorer and Syncthing-fork do and ask for `MANAGE_EXTERNAL_STORAGE`. The APK
is distributed by us (GitHub releases, no Google Play, whose policy restricts the permission to file managers and the
like). SAF stays as the fallback for people who decline, and for other apps' document providers. Code:
`ASync.App/Services/StorageAccess.cs` (`IStorageAccess`, `StorageVolumes`), the Android head's `Shared/PhoneStorage.cs`
(BCL: the volume mapping, what is out of reach, document-tree paths), `ViewModels/LocalFolderViewModel.cs`,
`StorageViewModel.cs`, `AndroidStorage.cs` and `AndroidTreeFactory` (`SafTree.cs`).

- **Permission:** manifest `MANAGE_EXTERNAL_STORAGE` (Android 11+, granted only by the person on the system's page), plus
  `WRITE/READ_EXTERNAL_STORAGE` with `maxSdkVersion=29` and `requestLegacyExternalStorage` for Android 8–10 (the runtime
  question there). `AndroidStorage.HasAllFilesAccess` is `Environment.IsExternalStorageManager` (cached for a second: it
  is asked on every call of a guarded tree). *Allow all files access* opens `ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION`
  for `package:ua.pp.chds.async`, else `ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION`. The app learns the answer when it comes
  back to the front (`MainActivity.OnResume` → `AndroidStorage.NotifyChanged` → `IStorageAccess.Changed`).
- **The flow (shared UI, `IPlatformServices.Storage`, null on desktops):** *Choose/Change folder…* opens
  `LocalFolderViewModel.ChooseAsync` (a dialog overlay; the Back button closes it). Without the permission: one short
  screen on why, *Allow all files access* or *Use the system picker* (`PickFolderAsync`); coming back without it says it is still off, with it the dialog turns into the picker.
  With it: ASync's own picker over real paths (System.IO): the volumes as buttons, the current place as a breadcrumb
  ("Internal storage › DCIM") and its path, subdirectories (hidden ones and Android/data, Android/obb left out), Up,
  *New folder here*, *Use this folder*. A chosen real path is stored on the server as is (`/storage/emulated/0/DCIM`:
  people read it in the web UI); a document tree it replaces gives its persisted permission back.
- **Volumes:** `StorageManager.getStorageVolumes` → `RawVolume` → `PhoneStorage.Map`: mounted read-write only (not
  `mounted_ro`, unmounted, removed), internal storage first, the same mount once; labels "Internal storage", else the
  system's description ("SD card", "USB drive" without one), the volume id added when two read the same. The directory
  is `StorageVolume.getDirectory` (API 30), else `/storage/<uuid>` (and `getExternalStorageDirectory` for the primary).
- **Out of reach:** Android/data and Android/obb (and below) are refused by `PhoneStorage.Check` and hidden by the tree
  (`PhoneStorage.HiddenUnder`: `Android/data`, `Android/obb` at a volume's root, `data`, `obb` in its Android directory):
  since Android 13 no app may read them, All files access or not; listing them would fail the whole run.
- **The tree:** `AndroidTreeFactory.Open` of a path on the shared storage (a volume, or under /storage, /sdcard, /mnt) is
  `GuardedTree(FileSystemTree, AndroidStorage.Blocked, HiddenUnder, name: the volume's label at its root, watchable:
  false)`. Not watched: a recursive inotify watch of a whole volume would run out of watches, and the phone runs folders
  on their schedule, on *Sync now* and when the app opens anyway. Modification times can be set (unlike SAF), so
  downloads keep their times. `Validate` refuses a shared path without the permission, in Android/data or obb, or missing.
- **Switching a SAF folder to its real path:** with the permission, a folder card whose path is an external-storage
  tree with a real path that exists (`PhoneStorage.RealPathOf`: `primary:` → the primary volume, `home:` → its
  Documents, `<uuid>:` → that volume; the Downloads provider's `raw:`/`msf:` ids have none) offers *Use the real path …*
  (an offer, never automatic). It is a `set-path`; the agent's next run sees `SyncState.Location` differ,
  `AndroidTreeFactory.SamePlace` maps both to the same real path, and the state is carried over ("Local file trees"):
  no re-upload, no conflicts (verified on the emulator: "0 up, 0 down, 0 deleted").
- **Turned off later** (Settings, or `appops`): every call of the guarded tree refuses, so a run stops before planning
  anything with "All files access was turned off for ASync… Nothing was changed here or on the server" (the folder's
  failed result, reported to the server like any failure, so it alerts if it lasts); a listing refused mid-run says the
  same. A missing root never deletes remotely, as before. WorkManager's runs and wake-ups go through the same tree. Turned
  on again, the next run continues with the state it had.
- **Automation (tests):** `choose-local <folder>`, `picker`, `picker-go|open|up|volume|use|allow|system|cancel`,
  `switch-real <folder>`, `storage [refresh]` (the volumes and the permission; `refresh` as if the app came back to the
  front, for permissions changed with `appops`), `show <control>` (scrolls a card into view for screenshots); `state`
  has `allFiles`, `folderDialog` and each folder's `realPathOffer`.
- **Tests:** `ASync.Tests`: `GuardedTreeTests` (the contract through the guard, every call refused when blocked, hidden
  paths, a TwoWay run stopping with the reason and deleting nothing, also when blocked mid-run, the switch from a tree
  with second-rounded times keeping the state, and without `SamePlace` everything uploaded again); `ASync.App.Tests`:
  `AllFilesAccessTests` (the volume mapping, `RealPathOf`, out-of-reach paths, breadcrumbs, the explanation turning into
  the picker, the picker's volumes, Download, new folders and refusals, the system picker as the fallback, Back, the
  switch offer, Settings, desktops without any of it, headless views at 360 px).

**Platform:** `AndroidPlatform` (`IPlatformServices`): the phone's name (Settings → device name, else the model), links in
the browser, *Open folder* in the Files app (best effort), notifications on a channel (Android 13's permission asked when
the first one is due), the theme, no start at login; `DeviceNoun` "phone" for the texts. The Back button closes the dialog,
then the settings, then the message, then leaves (`ShellViewModel.GoBack`). Layouts are the shared ones (360 px tested
headless on the desktop); the activity handles rotation and keyboard changes itself (one view model per process).

**Build and signing:** `scripts/package-android.sh` builds Release (`TrimMode=partial`: only the framework is trimmed, so
the client library's reflection JSON keeps working, with `JsonSerializerIsReflectionEnabledByDefault`), one APK for
android-arm64, android-arm (armeabi-v7a, since v0.1.6: phones running Android in 32-bit mode said "not compatible") and android-x64
(the third ABI makes the APK larger; before, arm64 and x64 52.8 MB, x64 alone 28 MB; 32-bit x86 is left out: no Android 8+ phone uses it), `--aab` an App Bundle too, the version from `VERSION`
(versionCode major·10000 + minor·100 + patch). Signed by the release keystore when `ASYNC_ANDROID_KEYSTORE`… are set (CI:
secrets), else by the SDK's debug keystore. Two build quirks: `UseDefaultPublishRuntimeIdentifier=false` (otherwise the SDK
adds linux-x64 to a trimmed Release build's RIDs and asks for a Mono pack that does not exist), and the ABI list comes as
`AndroidAbis` with commas through the environment (a `-p:` would split it; property functions escape `;`, hence the
`[MSBuild]::Unescape`).

**Automation (tests only):** `Automation` is a broadcast receiver that only a sender holding `android.permission.DUMP` may
reach (the adb shell, the system: no installable app can hold it): `adb shell am broadcast -n ua.pp.chds.async/
ua.pp.chds.async.Automation -a ua.pp.chds.async.AUTOMATION --es cmd state`, answered in the result data (state as JSON,
enroll, link, device code, scan, choose a folder — the real picker —, sync (answers a ticket; `run <ticket>` gives that
very run's result, since the agent also syncs by itself), pause/resume, unlock, theme, settings, back, `keyinfo`,
`selftest`, `stat`). Android 14+ does not let the shell enable a disabled component of a release build, so the permission
is the lock.

**Tests:** `ASync.Tests`: `LocalTreeTests` (the contract on `FileSystemTree`, symlinks, a tree without modification times
through TwoWay sync with conflicts, a backup from any tree restored), `DeviceKeyStoreTests` (DER → P1363, keystore-held
keys signing, sealed store files, migration to sealed); `ASync.App.Tests`: `InProcessAgentTests` (requests, refusals,
errors, cancellation, the event stream and its end, a slow subscriber, no agent, the shell on a real `AgentRuntime` without
a channel, the QR scan, opened links, Back, content-URI folders). `scripts/smoke-android.sh` (emulator; see the script's
header and "Milestones" for what it covers).

**Virtual file system:** the Android documents provider, built since (see "Android documents provider (M4-3)"), runs in
the app's process and reaches the same agent and the device's signed-in `AsyncApiClient`; nothing in the agent, the
gateway client or `ILocalTree` assumes the UI is the only caller or that everything is on local disk. The desktop
equivalents (Windows Cloud Files API, macOS/iOS File Provider, Linux FUSE) are planned next to the agent service the
same way.

## Android background work (M4-2)

Folders sync and back up with the app closed, the server can wake the phone, and runs follow per-folder conditions. Code:
`src/ASync.App.Android/BackgroundWork.cs` (WorkManager, the workers, notifications), `UnifiedPush.cs` (the connector and
the battery/vendor side), the shared decisions in `ASync.Client.Core/Background/BackgroundPlanner.cs` and
`ASync.Client.Core/RunConditions.cs` (BCL only, unit-tested).

**Who schedules:** on Android the agent no longer runs folders on its own interval or at start
(`AgentOptions.RunOnInterval = false`, `RunAtStart = false`): WorkManager does, so the system's rules (Doze, standby
buckets, constraints) and the app's process lifetime agree. The agent still runs on triggers while its process lives:
requests (*Sync now*, the workers), the server's `folder.changed` while connected, a reconnect (which now triggers the
download folders, since events were missed while the process was frozen), and the app coming to the front
(`AndroidAgent.AppOpened` → the shared `InAppAgent.AppOpened`, at most once a minute, runs every folder).
- **Periodic work** (`folder-<id>`, `ExistingPeriodicWorkPolicy.UPDATE`): every unpaused folder with a local folder, at
  max(interval, 15 min) (WorkManager's minimum), with its conditions as constraints (`UNMETERED`/`CONNECTED`, charging,
  battery not low). `BackgroundPlanner.Plan`/`Diff` keep it in line with the folder list on every change of it
  (`AgentRuntime.FoldersChanged`); what was applied is kept in `files/async/android-background.json`, so a process start
  changes nothing. Signing out cancels all of the app's work (tag `async`). Nothing is applied before the folder list was
  fetched once (`AgentRuntime.FoldersLoaded`), so a starting agent's empty list never cancels the schedule.
- **`FolderRunWorker`** (a `Worker`, stable Java name `ua.pp.chds.async.FolderRunWorker`): starts the agent if the
  process was started for it, then `AgentRuntime.RunAutomaticAsync(folder)` (waits up to 90 s for the device to sign in and
  load the folder). Files still settling (below) are run once more after the settle time, inside the same job. Stopped by
  the system (constraint lost, the job's time used up; with the keeper's foreground service a lost charger or low battery is left to
  the run's own guard, see "Run conditions"): the run is cancelled cleanly (`SyncAgent.CancelRuns`: the run ends
  *Deferred*, "Stopped; it continues on the next run", not reported as a failure) and the work answers Retry; busy
  (another device holds the lease) answers Retry too; a deferred run (conditions) or a failure answers Success (the
  failure is reported to the server, which alerts; the next period tries again).
- **Wake-ups** (`wake`, expedited, `APPEND_OR_REPLACE` so a wake during a run gets a run after it): the same worker with
  folder -1 runs `BackgroundPlanner.FoldersToWake` (a change: TwoWay and Mirror Download folders; overdue or a test: all).
- **The transfer keeper** (`TransferKeeperWorker`, unique `transfers`, expedited, KEEP): enqueued as soon as any folder
  runs (`AgentRuntime.FolderChanged` with `AnyActive`), whoever started the run (*Sync now*, a hub event, a worker). It
  promotes itself with `setForegroundAsync` to WorkManager's `SystemForegroundService`, declared `foregroundServiceType=
  dataSync` (manifest merge; `FOREGROUND_SERVICE_DATA_SYNC`), with a progress notification on the low-importance channel
  `async-transfers` (folder, files and bytes, a bar; `FOREGROUND_SERVICE_IMMEDIATE`) and a *Cancel* action
  (`WorkManager.createCancelPendingIntent`: the keeper stops, and with it every running run, cleanly). It ends three
  seconds after the last run. This is what keeps the network: M4-1 saw sockets destroyed as soon as the app left the
  foreground. **Android 12+ limits:** a foreground service cannot be started from the background unless the app is exempt
  from battery optimisation (or the app is visible: *Sync now*); then `setForegroundAsync` throws and the keeper carries
  on as an expedited job, which still holds the process and its network while it lasts. **Android 14/15:** the type is
  declared; dataSync services get 6 hours per 24 hours on Android 15, after which the system stops it
  (`STOP_REASON_FOREGROUND_SERVICE_TIMEOUT`); WorkManager 2.11 handles that and the keeper stops the runs cleanly. **Long
  transfers** therefore continue across cut-offs: uploads and downloads resume where they stopped ("Large files"), at the
  next periodic run or a retry.
- **New photos** (`media-trigger`, task 19): a one-time job with MediaStore content-URI triggers that runs the Photos folders when
  photos or videos appear, then schedules the next one (see "Extra data sources: Photos and videos").
- **The reminder** (`reminder-<id>`, one-off with an initial delay): N days (setting, default 3, 0 = off) after the
  folder's last successful run, the phone posts "<folder>: nothing synced/backed up for N days" (channel
  `async-reminders`). Every successful run replaces it (`AgentRuntime.FolderRan`); a new folder gets one from now. It
  needs neither the server nor push ("Working without push").

**Settle time** (`SyncOptions.SettleTime`, Android 10 s; 0 elsewhere; since task 26 an automatic run of a TwoWay or Mirror
folder uses the folder's quiet period when that is longer, with the folder's cap, see "Change tracking and full rescans"): a
path whose local file was modified less than that long ago is left out of the run entirely (no upload, download, delete or conflict; its sync state stays) and
counted as `SyncResult.Unsettled`; the agent triggers the folder again after the settle time, and a worker runs it once
more. That closes M4-1's open item: Android touches a new file's modification time again a few seconds after it was closed,
which uploaded it twice (tested: `RunConditionsTests.AFileModifiedMomentsAgo_WaitsForTheNextRun_AndIsUploadedOnce`).
Backups are not delayed (a snapshot of a half-written file is the usual backup behaviour, and costs no extra version).

### Run conditions

`FolderDevice.UnmeteredOnly`, `ChargingOnly`, `BatteryNotLow` (`RunConditionsDto`, all false = always), set by the person
(the web UI's device-folder form, `AttachDeviceRequest.Conditions`; null keeps them) or by the device (the apps' folder
*Conditions…* editor → control op `set-conditions` → `PATCH /api/sync/folders/{id}`). A change bumps the folder's
revision, so the devices reload.
- **Automatic runs keep them all:** interval, file changes, `folder.changed`, wake-ups, WorkManager. A person's request
  (*Sync now*, `async-cli sync`) ignores those it names: `SyncAgent.RequestRunAsync(..., ignore)` (null = all, as before
  1.5), control op `sync` with `ignore`, the hub's `folder.sync` second argument, `async-cli sync --keep-conditions
  wifi,charging,battery|all`. Requests that meet before a run ignore the union of theirs. In the agent:
  `SyncAgent.Conditions` (an `IDeviceConditionsProbe`) and `RunConditions.Blocked(conditions.Without(ignored))` before each
  run; a blocked run is a *Deferred* result ("Waiting for Wi-Fi (this folder syncs only on unmetered networks)"), shown as
  the folder's `Waiting` (the apps show it instead of the next run, with a *Waiting* pill; the server gets it through
  `ReportFolderState`, and the web UI shows a *Waiting* pill and the reason). Overdue detection still counts: a
  Wi-Fi-only phone that never sees Wi-Fi becomes overdue.
- **During a run** (`RunGuard.cs`): each run that keeps conditions has a `RunGuard`, which cancels it when one is lost. It looks
  when the system reports a change (`IDeviceConditionsProbe.Watch`), every 30 s by itself, and for the network also **before every
  request to the folder's storage** (`RemoteStorageBackend.BeforeRequest`: each file, upload part, listing and retry), because the
  event can come just after the switch and a retry must not go out over mobile data. A metered network stops a run once it is still
  metered after 5 s (`RunGuard.NetworkRecheck`, read again every second: a phone between two networks, or iOS's reading not yet
  updated); requests block in `CheckNetwork` meanwhile, so nothing goes out over mobile data, and the stop line describes what the
  device sees after the wait (`SyncAgent.NetworkRecheck`; zero in the agent's tests). The charger and the battery only after they were lost for a minute (`PowerGrace`: a loose cable). The run ends *Deferred* ("Stopped: no longer on
  Wi-Fi …"), is no failure (also when the broken transfer is noticed first), its transfers resume, and the folder shows
  *Waiting*. Conditions ignored by *Sync now* are not in the guard, so losing them changes nothing. A Sync now that
  does not get through (iOS's background time is over: `CancelRuns` with `StopCause.System`; a kept condition is lost or not there yet; failed;
  busy) keeps its ignored conditions for the runs that finish it, whatever starts them ("app opened"), until one goes through, a person
  stops it or asks anew, or 12 hours after it was asked (`SyncAgent.IgnoreKept`); in memory only, so not after the app was ended. A device's prune or check after the run keeps the same guard. The small requests around a run
  (releasing the lease, reports) still go out. The documents provider and the iOS File Provider have no guard: a person opened that file.
- **Holding again:** a waiting folder starts at once on the system's event; with `RunOnInterval` the agent also looks every
  `ConditionsRecheck` (30 s). **No flipping** (`SteadyWait`): the first stop is followed by a start as soon as the conditions hold;
  after each further one without a run that went through they must first hold without a break for 30 s, 1, 2, 4, then 5 min
  ("Waiting for a steady network and power"). That holds back every start by the folder itself, also `folder.changed` and the
  "reconnected" trigger that comes with each change of network; a request (a person, WorkManager, a background slot) runs at once.
- **Blank screen** (phones, `IPlatformServices.ShowBlankScreen`, Settings): the last resort for long runs, the app kept in front behind a
  native all-black full-screen view (Android a `Dialog` with `KeepScreenOn` and the bars hidden, iOS a `UIViewController` with the idle
  timer off), not an Avalonia page, because that leaves the system bars and insets lit. It starts and stops no runs.
  iOS: the idle timer setting is repeated every 20 s and on `didBecomeActive`, and `IosPresence` (`ios-in-front.json`) tells the activity log
  when the app left the screen with it on, or was ended while open: the iPhone then locks by itself, which looks just like the blank screen.
- **Sync now asks which to ignore** when the device has conditions for the folder (otherwise it runs at once): the apps'
  `SyncChoiceViewModel` (card's *Sync now*, the top bar's *Sync all* and the tray's *Sync now* with the union of the
  folders' conditions; the tray then shows the window) and the web UI's `SyncNowDialog`. Each condition shows whether it
  holds: the apps from the agent's status (`AgentStatusDto.Conditions`, read on the `status` request only, not with every
  event), the web UI from the device's last reported `DeviceStatusDto` (with its age). Only those that do not
  hold are ticked (ignored) at first; one that holds or is not known stays unticked and applies. A run that then waits says so: the apps at the top and as a notification ("Docs did not sync:
  Waiting for Wi-Fi…"), the web UI in the device's row ("Did not start: …"). The automation's `SyncNowCommand` and
  `SyncAllCommand` still ignore everything.
- **Stop:** a running sync or backup (not maintenance) can be stopped: the apps' card shows *Stop* instead of *Sync now*
  while it runs (control op `cancel`), the web UI's row shows *Syncing* / *Backing up* and *Stop* (`folder.cancel`),
  `async-cli stop [--folder]`. The run ends as *Deferred* ("Stopped; it continues on the next run"); what was transferred
  stays.
- **What each platform can see:** Android all three (`ConnectivityManager.isActiveNetworkMetered`, the sticky battery
  intent: plugged, level ≤ 15 % and not charging = low); WorkManager's constraints express the same three. Desktops and
  the CLI (`DesktopConditions`): Linux power from `/sys/class/power_supply` (mains/USB online, battery capacity; devices'
  own batteries such as a mouse's ignored; no battery = on mains), metered from NetworkManager's `Metered` property
  (`busctl`; yes/guess-yes = metered; no NetworkManager = unknown); Windows power from `GetSystemPowerStatus`, metered from the
  Network List Manager's `INetworkCostManager` (plain COM, no WinRT: fixed, variable, roaming or over the limit = metered);
  macOS power from `pmset -g batt`, metered unknown (`NWPathMonitor` takes Objective-C blocks; not done). **Events:** Android the
  default network's callback and the power and battery broadcasts (and one more look 2 s later: its answers can lag behind its own
  event); iOS `NWPathMonitor`, UIDevice's battery notifications and Low Power Mode; Linux `PropertiesChanged` of NetworkManager and
  UPower on the system bus (`LinuxConditionsEvents`, Tmds.DBus.Protocol; nothing without a bus or the services); Windows and macOS
  none, so the 30-second looks. **Unknown never blocks:** a rule the
  platform cannot check is ignored there, and the apps say so under the editor (`IPlatformServices.ConditionsNote`).

### UnifiedPush on the phone

The connector side of UnifiedPush's Android broadcast protocol, written against the spec (no library): distributors are
found with `queryBroadcastReceivers(org.unifiedpush.android.distributor.REGISTER)` (manifest `<queries>`), registration
sends `REGISTER` to the chosen package with a random token, the app id, a description and the AND_3 `pi` PendingIntent;
`PushReceiver` (exported) takes `NEW_ENDPOINT`, `REGISTRATION_FAILED`, `UNREGISTERED` and `MESSAGE` (`bytesMessage`, or
AND_1's `message` string), acknowledges messages (`MESSAGE_ACK` with the id) and enqueues the expedited wake. Broadcasts
with another token are ignored: another app cannot swap the endpoint or fake a message without the token (a faked wake
would only start a sync). The endpoint goes to the server with `PUT /api/sync/push` (`AgentRuntime.SetPushTargetAsync`)
as soon as the device runs; until the server took it the state says so, and it is sent again after a restart. *Turn off*
sends `UNREGISTER` and `DELETE /api/sync/push`. FCM (Google Play builds) and the relay stay out: no Firebase account.

### Battery optimisation

The dashboard shows a card once (until *Allow* or *Not now*) explaining why; *Allow* sends
`ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS` (permission `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`: fine for an APK,
restricted by Google Play's policy, which we do not use), *Battery settings* opens `ACTION_IGNORE_BATTERY_OPTIMIZATION_
SETTINGS`. `AndroidBackgroundServices.Hint` adds text for makers known to stop background work beyond Android's rules
(Xiaomi, Huawei/Honor, Samsung, OnePlus/OPPO/realme, vivo, ASUS, Meizu, Nokia, Sony, Motorola/Lenovo; dontkillmyapp.com):
text only, no vendor intents (they change between versions). The shared UI is `BackgroundViewModel` (the *Battery*
row of Settings → *Permissions*; Settings → *Background sync*: wake-ups, reminder; the dashboard prompt) over `IPlatformServices.Background`, null on
desktops.

**Automation for the smoke test** (no UI needed, so they work in a process WorkManager started): `bg` (works with their
ids, states and stop reasons, the keeper, push, battery, the conditions now, folders), `bg-push <package>`, `bg-unpush`,
`bg-wake <reason>`, `bg-conditions`, `bg-reminder <days>`, `bg-remind-now <folder>`, `bg-battery`; and `editconditions
<folder>`, `refresh` on the UI.

**Tests:** `ASync.Tests`: `RunGuardTests` (conditions lost and holding again during runs, with a fake probe and clock; no retry over
mobile data; the D-Bus signals on a private `dbus-daemon`), `BackgroundPlannerTests` (the plan, its diff, which folders a wake runs, the reminder's
delay and text), `RunConditionsTests` (the rules, sysfs/NetworkManager/pmset readings, the agent's gate against a fake
server: automatic runs wait and *Sync now* does not, `RunAtStart`, `CancelRuns` ending a run as deferred; the settle
time with a fake clock, also against a file of the same name on the other side), `PushTests`, `ApiPushTests`, `AlertTests`
(see "Push"); `ASync.App.Tests`: `BackgroundTests` (a folder's conditions and waiting shown and edited through the agent,
the battery prompt, UnifiedPush states, the reminder choice; headless views at phone size, none of it on desktops).

**Verified on the emulator** (`scripts/smoke-android.sh`, see the script's header and "Milestones"). How it is driven,
and what was learnt doing it:
- **Scheduled work with the app closed:** Home, then `am kill` (the process is gone; not `force-stop`, which would stop
  all of the app's jobs until it is opened), retried until the app is idle (`am kill` spares a process holding a
  foreground service). Before that, the folder's periodic work is made due in 25 seconds (automation `bg-due`: the same
  work enqueued afresh, CANCEL_AND_REENQUEUE, with that initial delay: a new periodic work's first run is due at once;
  WorkManager's `setNextScheduleTimeOverride` was not honoured on the emulator), and the system starts the app's process
  for its job (`Start proc … for service …SystemJobService`, then `FolderRunWorker`).
  Forcing the job instead (`cmd jobscheduler run -f -n androidx.work.systemjobscheduler <pkg> <id>`: WorkManager's jobs
  live in that namespace on Android 14+, and their extras naming the work are redacted in dumpsys, so the app reports its
  own jobs through `bg`) does not work: WorkManager skips periodic work that is not due ("executed before schedule").
  WorkManager also takes `am kill` for a force-stop ("Application was force-stopped, rescheduling") and gives its jobs new
  ids when the process next starts; the work itself is kept.
- **Mobile data:** `svc wifi disable`: the emulator's cellular network is metered, and JobScheduler shows the folder's job
  with CONNECTIVITY unsatisfied. Back on Wi-Fi the emulator does not always rejoin by itself: `cmd wifi connect-network
  AndroidWifi open`.
- **UnifiedPush:** the ntfy app (F-Droid build 1.25.2, `NTFY_APK`) with its default server set in its own settings to
  an ntfy container (`binwiederhier/ntfy`) at a fixed address on the stack's network (172.31.250.10): the server
  container posts there directly and the emulator reaches it through the host (its user-mode network connects from the
  host, which routes to the bridge). 10.0.2.2 cannot be used (a container has no such host), nor the host gateway (the
  host's firewall dropped containers' traffic to its own published ports).
- **Grep with pipefail:** `cmd | grep -q` fails although the text is there when grep's early exit kills the writer with
  SIGPIPE; the script compares captured output (`contains`).

## Android documents provider (M4-3)

The person's ASync folders show in the Files app and in every document picker (an app's "attach a file", "save to…"),
with files fetched when opened: nothing has to be synced to the phone first. This is the Android part of the virtual file
system plan (next steps below). Code: `src/ASync.Client.Core/Documents/` (BCL only, unit-tested: ids, the cache, the range
readers, `DocumentCatalog`), `src/ASync.App.Android/DocumentsProvider.cs` (`AsyncDocumentsProvider`, `AndroidDocuments`,
the host over the agent), `DocumentsAutomation.cs` (tests).

**Where it runs:** `AsyncDocumentsProvider` (authority `ua.pp.chds.async.documents`, declared in `AndroidManifest.xml`) is
part of the app's process. A provider is created before the application object, so its `OnCreate` does nothing; the first
query calls `AndroidAgent.EnsureStarted` and builds the process's one `DocumentCatalog` (`AndroidDocuments.Catalog`) over
`AndroidDocumentsHost`: the agent's folder list (`AgentRuntime.Folders` once `FoldersLoaded`), the signed-in client
(`AgentRuntime.Api`, new) for `RemoteStorageBackend` (the storage gateway) and `RepositoryAccess` (Backup folders), and
`AgentRuntime.Trigger(folder)` (new) for the phone's own local copy. The provider adds no endpoint, credential or check of
its own: every request is the device's own gateway request, so the server checks the folder's membership as for a sync.

**Roots and ids:** one root per device account (the app has one): "ASync — <server host>", summary the user name; no root
while the phone is not enrolled (`queryRoots` is empty); a root whose listing says "This phone was removed from …'s
account. Open ASync to enroll it again." when it was revoked (`AgentRuntime.RevokedMessage`, new). Document ids
(`DocumentId`) name places, never storage paths:
```
root                                   the account's folders (Mirror/TwoWay as f/…, Backup as b/…)
f/<folder>[/<path>]                    a Mirror/TwoWay folder, or a file or directory in it (plain layout)
b/<folder>                             a Backup folder: one directory per snapshot
s/<folder>/<snapshot>[/<path>]         a snapshot (32 hex digits) and its tree
```
`DocumentId.TryParse` accepts exactly one spelling per document: paths through `StoragePath.Normalize` (no `.`/`..`, no
empty segments), never `.async/…` (versions, trash, uploads are not documents), folder ids as plain positive numbers,
snapshot ids lowercase hex; anything else is "not found". `isChildDocument` is `DocumentId.Contains`.

**Mirror and TwoWay folders** (plain layout):
- **Listing:** one non-recursive gateway listing per directory, directories first, `.async` hidden. Listings are cached
  for 30 s (`ListingTtl`) and dropped on any change (below). The Files app asks on a binder thread and expects a quick
  answer: `DocumentCatalog.List(dir, wait)` waits up to 3 s, then answers with what it has and `EXTRA_LOADING`, and the
  fetch's end raises `Changed` → `notifyChange` on the directory's children URI, which makes DocumentsUI query again.
  Errors come back as the cursor's `EXTRA_ERROR` (shown by the Files app above an empty listing), notes as `EXTRA_INFO`.
- **Opening a file:** a file up to 128 MB (`AndroidDocuments.CacheFileBytes`) is fetched whole into the cache and opened as
  a real file: seekable for every app, and free to open again (offline too while it stays cached and the listing can be
  had). A larger one gets a **proxy file descriptor** (`StorageManager.OpenProxyFileDescriptor`, API 26, appfuse): each
  read becomes a ranged gateway request (`PlainRangeReader`, 2 MB windows, sequential reads served from the last window),
  so a player or viewer can seek and nothing is stored. A pipe (`createReliablePipe`) was rejected: it cannot seek, and
  PDF viewers, players and archive tools need to; a file larger than the cache could not be served at all. The proxy's
  callbacks run on a `HandlerThread` of their own per open file, blocking there is expected. A read that fails answers
  `EIO`; the app sees a read error, the provider stays up.
- **The cache** (`DocumentCache`, `cache/documents/files`): 512 MB, least recently used out first, files named by a hash
  of a key that names the content (document, size, modification time; a snapshot's file is immutable), so a changed file
  is a new entry and the old one ages out. Two opens of one file share one download; a download whose length differs from
  the stat (the file changed meanwhile) keeps nothing; `.part` files are removed at start. A file is pinned only while it
  is fetched and opened (an open descriptor keeps its bytes after eviction). Android may also clear `cache/` itself.
- **Writes** (TwoWay only, below): `openDocument(…, "w"/"wt"/"rw"/"wa")` hands out a temporary file (filled with the
  current content for `rw`/`wa`); when the app closes it (`ParcelFileDescriptor.OnCloseListener`) and it changed, it is
  uploaded with `DocumentCatalog.WriteAsync` → `PlainStore.PutAsync`, exactly a sync's upload: through `.async/incoming`,
  the old content kept as a version (not when it was empty, as a just-created file is), parts above 32 MB (resumable).
  A failed save posts a notification ("<name> was not saved: …"). `createDocument` stores an empty file at once (so it
  exists for every device; a taken name gets " (1)" as Android expects) or, for a directory, keeps it on the phone until
  a file is put in it (the plain layout syncs no empty directories; it is listed with that note). `renameDocument` and a
  move within the folder are `PlainStore.MoveAsync` per file (a taken name is refused, never replaced), `deleteDocument`
  is `PlainStore.DeleteAsync` per file (into `.async/trash`, restorable in the web UI), `copyDocument` streams through the
  phone (the gateway has no copy) into a free name, also out of another folder or a snapshot (restoring a file from a
  backup into a TwoWay folder is a copy in the Files app); a move from another folder is a copy, then the original goes
  to its folder's trash. After every change: `POST …/changed` (the other devices get `folder.changed`), the listings
  involved are dropped and notified, and the folder's local copy on this phone (if any) gets an automatic run.
- **Mirror folders are read-only here** (`DocumentCatalog.Writable`): a Mirror folder belongs to its uploading device,
  whose next run makes the storage equal to its own folder again, so a write from the phone would be undone silently. The
  listing says so (`EXTRA_INFO`); copying out works.
- **No lease:** writes do not take the folder's lease (a device's reconcile can hold it for minutes; the Files app cannot
  wait). Each write is one `PlainStore` operation; a reconcile running meanwhile sees it as a remote change on its next
  run, and an upload of the same file by another device at the same moment keeps the other content as a version. Nothing
  is lost either way.

**The phone's own synced copy:** when the folder is also synced to a local path on this phone, the provider still reads
and writes the storage (the truth every device converges on), then triggers the folder's ordinary automatic run
(`AndroidDocumentsHost.SyncLocalCopy`; run conditions apply, as for any background run). That run sees the storage
changed and its local file unchanged, and downloads it: no conflict copy comes of the provider's own writes, and an edit
made to the local file in the meantime is a real conflict, handled as always (the local version kept as a conflict
copy). Serving the local copy when it is current was not done: it would need the sync state's view of "current" in the
provider, and a stale local copy would show other content than the server does.

**Backup folders** (read-only): `b/<folder>` lists the snapshots newest first, named "yyyy-MM-dd HH:mm · <short id>"
(this phone's time zone; sorting by name sorts by time; the summary names the device it came from), and each snapshot
its tree (symlinks left out). The repository is opened per folder and kept 10 idle minutes: Transport folders with the
server's key (`GET …/repository-key`), end-to-end ones with this phone's unlocked keys; a locked one answers
`EXTRA_ERROR` "… is end-to-end encrypted: unlock it in the ASync app to browse its snapshots." (not set up: "set up its
encryption in the ASync app"). As on the server, the snapshot list is read before the index, a snapshot outside that set
reloads both, and listing the snapshots reloads them. Files are read by chunk (`SnapshotRangeReader`: each chunk's plain
length is in the index, so an offset maps to a chunk without reading the ones before it), whole into the cache or through
the proxy descriptor like plain files. A chunk the index does not know (a prune moved it) reloads the index once. No
repository lock is taken for reads: a prune only removes data no snapshot uses, and a snapshot forgotten while it is open
fails the read (with a message), it does not hand out wrong bytes (every chunk is checked against its id).

**Change notifications:** `AgentRuntime.RemoteFolderChanged` (new; from `SyncAgent.RemoteChanged`: every `folder.changed`,
Backup folders included, and 0 after a reconnect, when events may have been missed), this phone's own runs
(`FolderRan`) and the provider's own writes drop the folder's cached listings and `notifyChange` exactly the directories
that were cached (the ones a Files window may show). The folder list or the account changing (a signature of device,
revocation and folder revisions, since `FoldersChanged` fires with every status) notifies the roots URI; signing out
clears the cache.

**Search and recents:** `FLAG_SUPPORTS_SEARCH`: file names containing the text, across the Mirror and TwoWay folders, from
one recursive gateway listing per folder kept 60 s (`SearchTtl`), newest first, at most 100. `FLAG_SUPPORTS_RECENTS`: the
64 most recently modified files of the last 45 days from the same listings. Backups are not searched: it would read every
tree of every snapshot.

**Thumbnails:** images up to 10 MB (`FLAG_SUPPORTS_THUMBNAIL`) are fetched into the cache (so opening one afterwards costs
nothing), decoded with `BitmapFactory` at a power-of-two sample size for the requested size and kept as JPEG in
`cache/documents/thumbs` (cleared past 500).

**MIME types:** Android's `MimeTypeMap` by extension, else `application/octet-stream`; a file created with a MIME type
and no extension gets its extension.

**Errors** never end the provider's process: every call runs inside `Guard`, which turns anything into the
`FileNotFoundException` Android expects (and the Files app shows) with `DocumentCatalog.Describe`'s message ("Cannot reach
the ASync server…", "This folder is no longer shared with this phone.", "… is a Mirror folder: it is read-only here.");
listings carry theirs in `EXTRA_ERROR`; a managed exception escaping a Java callback would crash the app.

**Network use:** run conditions do not apply to a file the person opens or saves (only to background syncs). Transfers of
4 MB and more (or of unknown size) start the transfer keeper of "Android background work": the same `async-transfers`
notification, "Fetching <name>"/"Saving <name>" with bytes and a bar, the dataSync foreground service that keeps the
network, and *Cancel* (stops the provider's transfers too, `AndroidDocuments.CancelTransfers`). A save still uploading
after its descriptor closed keeps the keeper going.

**Security:** the provider is `exported` only as Android requires for a documents provider, guarded by
`android.permission.MANAGE_DOCUMENTS` (a signature permission only the system's DocumentsUI holds) with
`grantUriPermissions`, so another app reaches a document only through a grant the person gave by picking it (and the
provider revokes grants of renamed, moved and deleted documents). The adb shell is refused too (checked by the smoke
test). Nothing in the provider reaches the agent's controls; it reads and writes only through the gateway, as the device.

**Gotcha: never read a proxy descriptor in the process that serves it.** The first smoke run read the 200 MB file through
the provider from inside the app (the automation receiver) and the whole process hung (ANR, every thread stopped,
`debuggerd` could not dump it): the reading thread waits in the kernel for appfuse, which only the app's own serving thread
can answer, and the .NET runtime's stop-the-world GC signals every thread to suspend; the one in the FUSE wait cannot
respond, so the GC waits forever while the server thread is already suspended. Callers are other processes (DocumentsUI,
the app the person picked a file for), so the provider is fine. The smoke test reads files in another process: the app
grants the adb shell a read permission for that one document (`docs grant`, `grantUriPermission`, as DocumentsUI grants
the app a person picked a file for) and `adb exec-out content read --uri …` reads it; a child process of the app can
open neither `/proc/<pid>/fd/<n>` nor the `/mnt/appfuse/…` file. Nothing in the app may read its own documents'
descriptors (thumbnails read the cache file directly). Also: in .NET for Android, disposing a `ParcelFileDescriptor` does
not close it; a writer that only disposes is "leaked" for the provider (`OnCloseListener` gets an error) and nothing is
saved, as Android intends for a writer that may have failed. Close it.

**Tests:** `ASync.Tests/Client/DocumentsTests.cs` (41): ids round trip and refuse what escapes (`..`, `.async`, other
spellings, bad snapshot ids), parents, children and containment, Android's unique names; the cache's LRU order, pins, a
shared download, a changed file not kept, a restart; the root (and a revoked account's message), plain listings without
`.async`, missing directories and folders, Mirror read-only; create/write keeping versions (not of the empty created file)
and notifying, new directories until a file goes in, rename/move/delete into the trash with taken names refused, copies
within and across folders and out of a snapshot, a move across folders; snapshots newest first, a newer snapshot found by
reloading the index, trees, cached and scattered random reads, end-to-end folders asking to be unlocked, windowed ranged
reads, the "loading" answer and its change notice, search and recents. On the emulator: `scripts/smoke-android.sh`,
section "documents provider" (below).

**Next steps for the other platforms** (separate tasks; the same `DocumentCatalog` serves them, since it is BCL only):
- **Windows: Cloud Files API** (`CfRegisterSyncRoot`, placeholders, hydration callbacks) in the agent service: a sync root
  per folder, placeholders from the listings, `FETCH_DATA` answered from `DocumentCatalog`'s readers, writes uploaded on
  close, pinned/online-only states mapped to the cache.
- **iOS: File Provider** — done in task 25 ("iOS File Provider (task 25)"): an `NSFileProviderReplicatedExtension` with the
  catalog behind it, the working set from `folder.changed` through a change log.
- **macOS: File Provider**: the same extension's shared code (`src/ASync.App.iOS.FileProvider/Shared`) behind a macOS
  extension of the desktop app (an app bundle with an embedded `.appex`, signed with Developer ID; the agent service writes
  the account file and the signals as the iOS app does).
- **Linux: FUSE** (libfuse 3 through a small binding, or a `fuse-t`-like user-space mount) run by the agent service, a
  mount per account (`~/ASync`), the cache as here.
- The documents provider itself: an end-to-end Mirror/TwoWay layout (not there yet), a `ContentObserver` for SAF folders.

## iOS app (task 21)

`src/ASync.App.iOS` (net10.0-ios, iOS 15+, bundle id `ua.pp.chds.async`, the same id family as Android) is the Avalonia.iOS head
of the shared `ASync.App`: enroll, show and sync folders, add folders from the app. Background work (BGTaskScheduler, run
conditions, the reminder, APNs wake-ups) is task 22 ("iOS background work (task 22)"), photos (PhotoKit) task 23, contacts and
calendars (Contacts, EventKit) task 24, the File Provider extension task 25. Like the Android head it is not in `ASync.slnx`:
it needs the `ios` workload and Xcode, so it builds only on a Mac, which here means GitHub's macOS runners (`ios.yml`, below);
`scripts/check-ios.sh` compiles its C# on Linux against the iOS reference assemblies (`Microsoft.iOS.Ref`) and Avalonia.iOS's
library, warnings as errors, with the platform analyzer set to iOS 15, without building an app. That is how the head is
developed: on Linux first, then one batched run on a Mac.

**Structure.** `AppDelegate.cs` (`Program.Main`, `AppDelegate : AvaloniaAppDelegate<IosShellApp>`, one scene and one view),
`IosAgent.cs` (the agent), `IosPlatform.cs` (`IPlatformServices`), `Keychain.cs` (device key, store key), `Bookmarks.cs`
(NSURL bookmarks), `QrScanner.cs`, `CrashReports.cs` (installed first in `Main`: an unhandled .NET exception, one passed to
Objective-C or an unobserved task's goes to `Documents/ASync crash report.txt`, which the Files app shows: TestFlight's crash
feed is slow and native-only), `Automation.cs` (tests only), and `Shared/`: plain C# (BCL, the engine, the client library)
compiled into the head **and linked into `ASync.App.Tests`**, where it is tested on Linux: `IosFolders.cs` (locations, the
bookmark store, the tree factory and trees), `IosSecrets.cs` (the sealing format, the public key's encoding),
`IosBrowseScope.cs`. The project keeps room for an app extension and an app group (task 25):
`Entitlements.plist` is used only when the app is signed and holds the Keychain group (`$(AppIdentifierPrefix)ua.pp.chds.async`)
that the extension will share; the app group and `aps-environment` go there with their tasks. The plists carry no XML
comments (the build's plist reader); the csproj explains them.

**The agent runs in the app's process** (`IosAgent`, as `AndroidAgent`): one `AgentRuntime` per process, `AgentMode.InApp`,
`ControlChannel = false`, `WaitForIdentity`, the sealed store and the Secure Enclave keys, `IosTreeFactory`, `IosBrowseScope`;
the shared view models reach it through `InProcessAgentConnector`. Since task 22 it schedules as Android does (`RunAtStart` and
`RunOnInterval` false, BGTaskScheduler from `BackgroundPlanner`, the conditions from iOS): see "iOS background work (task 22)".
The store is `Library/Application Support/async` (not Documents, which the Files app
shows, and not .NET's `SpecialFolder.ApplicationData`, which is `Documents/.config` on iOS), excluded from backups
(`NSURLIsExcludedFromBackupKey`: its keys stay on this device, so a restored copy could not be read anyway); the log is
`Library/Logs/async.log` (`RollingFileLoggerProvider`) and stdout. HTTP is .NET's own stack (`UseNativeHttpHandler=false`), as on
Android and the desktop; `NSURLSession` comes with background transfers. Release builds are AOT with the interpreter for what AOT
cannot compile ahead (`MtouchInterpreter=-all`; the client library's reflection JSON), `TrimMode=partial`.

**Device identity** (`Keychain.cs`; the server and its formats unchanged):
- `SecureEnclaveDeviceKeys : IDeviceKeyStore` makes an EC P-256 key with `SecKeyCreateRandomKey` in the **Secure Enclave**
  (`kSecAttrTokenIDSecureEnclave`, permanent, application tag `ua.pp.chds.async.device.<guid>`, access control
  `AfterFirstUnlockThisDeviceOnly` + `PrivateKeyUsage`), never exportable; the identity keeps `ioskey:<tag>` (the store writes
  `ref:ioskey:<tag>`). The simulator has no Secure Enclave: only there (`Runtime.Arch == SIMULATOR`) a failed Secure Enclave key
  falls back to an ordinary Keychain key with the same accessibility. The public key is `SecKeyCopyExternalRepresentation`
  (X9.63, `04 ‖ X ‖ Y`) turned into the SubjectPublicKeyInfo the server keeps (`AppleKeys.SpkiFromX963`: the fixed P-256 prefix);
  signatures are `ecdsaSignatureMessageX962SHA256`, DER, converted with `EcdsaSignatures.DerToP1363` (tested against .NET's own
  DER signatures and SPKI). After-first-unlock accessibility is what lets task 22's background work sign in while the phone is
  locked; a phone that has not been unlocked since it started says so instead of failing obscurely.
- **The store is sealed** (`SealedStoreProtector`, `ISecretProtector` with `SealsFiles`): AES-256-GCM under a 32-byte key kept as
  a Keychain generic password (`KeychainSealingKey`: service `ua.pp.chds.async.store`, `AfterFirstUnlockThisDeviceOnly`, never
  synced or backed up), written as `ioskc:1:<id>:base64(nonce ‖ ciphertext ‖ tag)` with `ioskc:1:<id>` as associated data (a
  value cannot stand in for another secret or another format version; a newer version's value says "update the app"). Files of
  an earlier format (plain JSON, plain or another protector's secrets) are read and rewritten sealed by `FileClientStore`, as on
  Android. Tested: round trip, the id and version bound, another key, damage, the store wholly sealed with the key reference
  inside, a plain store migrated (`IosTests`).
- Sign-out (`forget`) deletes the device key from the Keychain; a failed enrollment deletes the key it made (the agent's
  existing behaviour through `IDeviceKeyStore.Delete`). The store key stays (it seals nothing once the files are gone).

**Enrollment** (the shared `EnrollViewModel`): server and code; a pasted `async://pair` link; an **opened** one: `CFBundleURLTypes`
registers `async`, Avalonia hands opened URLs (also the one that launched the app, from the scene's connection options) to
`IActivatableLifetime.Activated` as `ProtocolActivatedEventArgs`, and the shared `PairingLinkInbox` (Android uses it too) keeps the link until the shell shows the
enrollment form (a cold start first connects to the agent) and drops it when the device is enrolled already (tested); *Scan the
QR code* (`QrScanner`: an `AVCaptureSession` with `AVCaptureMetadataOutput` for QR codes, the system's decoder, no third-party SDK,
`NSCameraUsageDescription`; not offered without a camera, as on the simulator) enrolls at once; the device-code flow.
`OffersWebUi` is false as on Android. Plain `http://` servers work: the app's HTTP stack is .NET's, which App Transport Security
does not cover, and `NSAppTransportSecurity` allows arbitrary loads and local networking for the system's parts
(`NSLocalNetworkUsageDescription` for iOS 14's local network prompt).

**Folders** (`IosFolders.cs`). An app reaches its own container and the folders the person picks; nothing else. Local paths:
- **`~/Documents/…`**: the app's Documents, which the Files app shows as *On My iPhone › ASync* (`UIFileSharingEnabled`,
  `LSSupportsOpeningDocumentsInPlace`). Never an absolute path: iOS moves an app's data container (its UUID changes on
  reinstalls, restores and some updates), so the factory reads `/…/Containers/Data/Application/<UUID>/…` of an earlier install,
  and the current container's absolute path (what the web UI's browsing hands over), as the same `~/…` place
  (`IosLocations.HomeRelative`), and the tree's `Location` stays `~/…` so the sync state does not see a move (`HomeTree`).
- **`bookmark:<id>/<where>`**: a folder chosen with the system's document picker (`UIDocumentPickerViewController` for
  `UTType.folder`) outside the app: On My iPhone, iCloud Drive, another app's provider. Kept as a **security-scoped bookmark**
  (`NSURL bookmarkData`, made while the picked URL is accessed; on iOS a picked URL's bookmark carries its scope implicitly) in
  `bookmarks.json` of the store, by id; the part after the slash is only for people ("iCloud Drive › Work", from the picked path:
  `Mobile Documents/com~apple~CloudDocs`, an app's iCloud container, `File Provider Storage`) and is what the web UI shows. A
  folder picked inside the app's own Documents is stored as `~/Documents/…` instead. `BookmarkTree` resolves the bookmark
  (`URLByResolvingBookmarkData`, without UI), starts accessing it and keeps it open while the process lives, resolving again
  after a minute or when its folder is missing (a folder moved in the Files app is followed); a **stale** bookmark is made again
  and kept. When it cannot be resolved (the folder deleted, the provider gone, the app reinstalled so the id is unknown) the tree
  does not exist, `UnavailableReason` says why and "Choose the folder again with Change folder…", and every call throws
  `UnauthorizedAccessException` with that reason: a run stops before changing anything and never takes the folder for empty (as
  a revoked SAF tree). Bookmarks no folder uses any more are forgotten when the folder list changes (`IosTreeFactory.Prune`, an
  hour's grace for one a form is still filling in; never on a starting agent's empty list), not when the picker answers (the
  change may still be refused).
- Anything else (the web UI's "choose on the phone", a path typed for another device) is a tree that does not exist with "This
  folder has no place on this iPhone yet: choose it with Change folder…". `Validate` (set-path, adding folders) refuses paths
  outside `~/Documents` and missing ones with what to do. `SamePlace` maps a container path, its `~/…` and a bookmark of a folder
  in the container to one place. Nothing is watched (`Watchable` false: no file-change events for an app); folders run on their
  interval, on *Sync now* and when the app comes to the front. Modification times can be set (POSIX underneath).
- Providers that are not local (iCloud Drive's files not yet downloaded, other apps' file providers with placeholders) are read
  through `NSFileCoordinator` since task 25 (`CoordinatedTree`, see "iOS File Provider (task 25)").
- *Choose folder…* (`IosPlatform.PickFolderAsync`) opens the document picker at the folder's current place or Documents; *Open
  folder* opens the Files app there (`shareddocuments://`). *New folder…* / *Add to a folder…* (task 18) use the same picker for
  "where it lives"; end-to-end setup and unlock are the shared dialogs.
- Tested (`IosTests`, with a fake `IBookmarkResolver`): the path forms and display names, the bookmark store, the local tree
  contract (`LocalTreeContract`, linked) through `BookmarkTree`, resolving once and again after a move, stale bookmarks, every
  failure message, pruning, the container move. `scripts/smoke-ios.sh` runs the same contract on the simulator (`selftest`:
  bookmarks made by NSURL).

**Browsing from the web** (task 17): `IosBrowseScope` offers *On My iPhone › ASync* (the app's Documents) as the only starting
point, nothing above it (the rest of the container is the app's private data with the device's key) and refuses everything
else; picked folders are not browsable from the web (they need the picker on the phone, like Android's document trees).

**Platform:** `IosPlatform`: the device's name (since iOS 16 "iPhone" without Apple's user-assigned-name entitlement; people
rename it in the form), `DeviceNoun` "iPhone"/"iPad", links in Safari, notifications through UserNotifications (permission asked
when the first is due), the theme, no start at login, no self-update (a newer .ipa from the releases).

**Automation (tests only):** a TCP socket on 127.0.0.1, only when the app is launched with `ASYNC_APP_AUTOMATION=<port>`
(`SIMCTL_CHILD_ASYNC_APP_AUTOMATION=47821 xcrun simctl launch`: only `simctl` or a debugger sets an app's environment; an app
opened from the home screen never has it). Not a Unix socket as on the desktop: .NET throws PlatformNotSupportedException
for `UnixDomainSocketEndPoint` on iOS (found in the first simulator run); a simulator app shares the Mac's loopback. One line per command, one line of answer (state,
enroll, link, devicecode, sync/run tickets, choose (the real picker), pick (what the next picker returns), bookmark (made by
NSURL as the picker does), add-folder…, setup/unlock, signout, keyinfo, haskey, files, selftest, theme, show…: see the file).

**Photos** (task 23): PhotoKit into the `MediaTree` of task 19, see "Photos and videos" → "iOS photos (task 23)".

**Contacts and calendars** (task 24): the Contacts framework and EventKit into task 20's collection trees, see "Contacts and calendars"
→ "iOS contacts and calendars (task 24)".

**The Files app location** (task 25): the File Provider extension, and the app group (the store lives there), see "iOS File
Provider (task 25)". Since then the store is in the group's container when the build has the group.

**Not yet:** the File Provider's search, recents and thumbnails (task 25's limits). The camera
scanner is only exercised on a device (the simulator has no camera; the simulator's Secure Enclave key worked in CI, the Keychain fallback
stays for simulators without one); the unsigned .ipa has not been tried on a phone yet.

## iOS background work (task 22)

Folders sync and back up without the app open, as far as iOS allows, with the decisions Android uses (`BackgroundPlanner`,
`RunConditions`, `AgentRuntime.RunAutomaticAsync`, the reminder). Server and repository formats are unchanged. Code:
`src/ASync.App.iOS/BackgroundWork.cs` (the iOS calls), `Shared/IosBackground.cs` and `Shared/IosBackgroundTexts.cs` (plain C#, the
decisions; linked into ASync.App.Tests: `IosBackgroundTests`, `BackgroundTests`), the exports in `AppDelegate.cs`, the scheduling
changes in `IosAgent.cs`.

**What iOS allows, and how the app uses it.** iOS decides when an app runs in the background; an app can only ask:
- **Who schedules:** the agent no longer runs folders on its interval or at start (`RunOnInterval = false`, `RunAtStart = false`,
  as on Android). Folders run on requests (*Sync now*, *Back up now*), on the hub's events while connected, on a reconnect, when
  the app comes to the front (`IosAgent.AppOpened` on `UIApplication.didBecomeActive`, also at launch: at a cold start it waits
  for the folder list, then runs every folder; at most once a minute), while the app stays open when a folder is due (a
  five-minute check of `IosBackgroundPlan.IsDue`: background tasks never run while the app is in the foreground), from the
  background tasks and from pushes. Task 21's Avalonia `ActivationKind.Background` trigger is gone.
- **BGTaskScheduler** (`UIBackgroundModes` fetch + processing, `BGTaskSchedulerPermittedIdentifiers`): three tasks, registered in
  `application:willFinishLaunchingWithOptions:` (iOS requires it before launch ends, also for a background launch):
  `ua.pp.chds.async.refresh` (`BGAppRefreshTaskRequest`: about 30 s; download folders, small changes) and
  `ua.pp.chds.async.processing` (`BGProcessingTaskRequest`, `RequiresNetworkConnectivity`: minutes, typically at night on the
  charger) and `ua.pp.chds.async.charging` (the same with `RequiresExternalPower`). `IosBackgroundPlan.Requests` maps
  `BackgroundPlanner.Plan`: no folders, no tasks; refresh and processing at the shortest interval of the folders that need no charger
  (at least 15 min); charging at that of the charging-only folders, so they do not hold the others back. A folder whose run was cut
  off (`Interrupted`, until a run goes through) asks for 15 min instead of its interval. The earliest begin is a lower bound only:
  iOS runs tasks when it chooses (usage, battery, Low Power Mode, Background App Refresh), typically hours apart, one pending
  request per identifier. A task runs the folders that are due (`FoldersFor`: no success here yet, or the interval is over, less
  five minutes; or its last run was cut off; only the charging task takes charging-only folders unless the phone charges) through `RunAutomaticAsync`, so the
  run conditions apply. Requests are submitted again **after every task of that kind** (a new earliest begin) and **when the
  folder list changes the plan** (`Diff` against the keys kept in `ios-background.json` and BGTaskScheduler's pending requests: an
  unchanged plan submits nothing, so a folder-list change never moves the next slot further out; a request iOS dropped, after a
  force-quit or a reinstall, is submitted again). Nothing is applied before the folder list arrived (`FoldersLoaded`), so a starting
  agent's empty list never cancels them; signing out cancels every task and reminder. **Expiration:** the handler cancels the
  token; the coordinator calls `SyncAgent.CancelRuns` (the runs end *Deferred*, "Stopped; it continues on the next run", not
  reported as failures) and the task completes with `setTaskCompleted(success: false)`; success is true when nothing was cut off,
  failed or busy (`IosBackgroundPlan.Succeeded`; a run deferred by its conditions counts as done). The last task's kind, time and
  outcome are kept (`LastTask`).
- **Run conditions** (`IosDeviceConditions`, `IosConditions.Map`): metered = `NWPath.isExpensive` (cellular, a phone's hotspot) or
  `isConstrained` (Low Data Mode), unknown without a satisfied path; charging = `UIDeviceBatteryState` Charging or Full; battery low
  = at most 15 % and not charging, **or Low Power Mode** (`DeviceConditions.LowPowerMode`: "Waiting: Low Power Mode is on"). The
  battery is read on the main thread and followed through UIDevice's notifications; the simulator reports none (unknown: those
  rules are ignored there, and `ConditionsNote` says so). A blocked automatic run ends *Deferred* and the apps show *Waiting*, as
  on Android.
- **Transfers that outlive a run:** `RunKeeper` holds `UIApplication.beginBackgroundTask` while any folder runs (whoever started
  it), so leaving the app does not freeze a run at once; when iOS says the time is up, the runs are cancelled cleanly and the
  assertion ends (iOS kills apps that do not). Resumable uploads and downloads ("Large files") continue at the next run.
  What iOS may go on with while the app is suspended is in "iOS uploads by the system" below. During a background task
  (`RunKeeper.Slot`) it holds nothing and stops nothing: that background time ends after 5 minutes at most, and stopping the runs then
  completed the task, although iOS had not ended it (1.13's log: all six slots stopped after 4 min 51 s to 4 min 56 s this way). Only the task's own
  expiration ends its runs.
- **After iOS stopped the runs, none starts by itself** (`SyncAgent.RestAfterSystemStop`, set on iOS only): a trigger that waited (new photos,
  uploads finished) started the next run at once, which iOS froze half way or ended the app for. What was triggered runs after `Resume`: the app is
  opened, a background task or a wake-up begins, or somebody waits for a run (`RequestRunAsync`). Android's scheduler stops single
  workers while the app may be open, so it does not use this.
- **A sync the person starts goes on (iOS 26)** (`IosContinuedSync`, `ContinuedTask.cs`): `AgentRuntime.SyncRequested`, with the app on the screen,
  submits a `BGContinuedProcessingTask` (`ua.pp.chds.async.sync.<guid>`, the wildcard in Info.plist, registered when needed, strategy *Fail*: at
  once or not at all). While it is active `RunKeeper` does not stop the runs when the background time is up; progress goes to iOS every
  second and never backwards; its expiration (the person's stop, or iOS) stops the runs as a background task's does. Never for
  automatic runs: iOS allows it only for what a person started. Not tried on a device. Progress goes out of 1,000,000; while there is no
  total yet it moves by 100 a second when the run did something (`ProgressSnapshot.Work` counts the requests to the storage), as iOS may end a task that
  stands still.
- **iOS gets its answer in time** (`IosDeadline`): `setTaskCompleted`, a push's fetch completion and the uploads' completion handler never wait for a run
  that does not stop: 3 s after a task's expiration, 28 s after a wake-up (`IosWake.Longest`). The next task of a kind is submitted when one begins
  (`AskForNext`), from the kept request when the folder list does not arrive. Every `handleEventsForBackgroundURLSession` answers its own handler.
- **Why iOS ended the app** (`ExitReports.cs`, `Shared/IosExits.cs`): MetricKit's daily payload counts the background exits by cause, its diagnostics bring
  native crashes (stack into `ASync crash report.txt`), hangs and CPU exceptions. What ASync did wrong is a warning and a line in the server's log;
  closed for memory while suspended is normal and stays local. Android's counterpart is `getHistoricalProcessExitReasons`
  (`ExitReports` in `BackgroundWork.cs`, words in `Shared/AndroidEndings.cs`), told once per record (`BackgroundState.LastExit`).
- **Nothing iOS ends stops a run while the app is on the screen** (`IosStop`, in `IosBackground.StopRuns`, the one way iOS's limits stop runs: the
  continued task, `RunKeeper`, background tasks, silent pushes, the uploads' wake-up). `StopRuns` names what ended; the run's message carries it
  (`CancelRuns(why:)`: "Stopped: iOS ended …; it continues on the next run (…)"). `FolderRunResult.Conditions` tells a run held back by its
  conditions from one that was stopped: only then do the apps offer to ignore a condition.
- **PhotoKit's upload extension (iOS 26.1/27) is not used:** its Info.plist must name the server's base URL (`BackgroundUploadURLBase`) at build time, but
  everyone's server is another one; it uploads the library's files as they are (no encrypted folders); it needs an App ID and a profile of its
  own and does not run in the simulator.
- **Waking on movement** (`MoveWake`, *Settings → Background sync*, off by default): CoreLocation's significant-change service, which also
  starts a closed app. `Moved` runs what a refresh task would, at most every 10 minutes (`TakeMove`), under a background assertion. The
  location handed over is never read, stored or sent. It needs "Always"; the card says when that is missing.
- **The reminder** (`IosReminder`, `NotificationReminders`): a pending `UNNotificationRequest` per folder (`reminder-<id>`,
  `UNTimeIntervalNotificationTrigger`) N days (Settings, default 3, 0 = off: the same setting and default as Android) after its
  last successful run here (or from now for a new folder; `LastSuccess` in the store), replaced by every success
  (`AgentRuntime.FolderRan`), all rescheduled when the setting changes; text from `BackgroundPlanner.ReminderText` with an iOS hint
  ("Background App Refresh or Low Power Mode"). It needs neither the server nor push. A `UNUserNotificationCenterDelegate` shows
  notifications also while the app is open.
- **Notification permission, asked at a sensible moment:** never as a question at launch. At start the app asks for
  **provisional** authorization (granted without a question; notifications arrive quietly in Notification Center): found in the
  first simulator run, iOS keeps **no pending requests at all** for an app without any authorization, so without this the
  reminders would silently not exist; once authorization arrives every reminder is scheduled again from its folder's last
  success (`RefreshReminders`). The shared dashboard prompt
  (`BackgroundViewModel`, iOS texts from `IosBackgroundTexts`) shows "Let ASync remind you" while the question is open (never asked, or provisional only); *Allow*
  asks it (`requestAuthorization`, alert + sound + badge); choosing reminder days in Settings asks it too; a failure notification
  (task 21's `Notify`) asks when the first one is due. After an answer, yes or no, the prompt does not come back (no nagging); the
  card says when notifications are off. **Background App Refresh** (`UIApplication.backgroundRefreshStatus`) takes the place of
  Android's battery exemption in the same card: off or restricted, the card says so and *Allow*/*iOS Settings* open the app's page
  in Settings; Low Power Mode is mentioned while on.
- **"Back up now":** App Intents cannot be built from .NET (their metadata is produced by the Swift compiler), and SiriKit custom
  intents need Xcode's intent code generation and an extension; `NSUserActivity` shortcuts are not reachable either (Avalonia's
  scene delegate handles only web-browsing activities). What is built: a **home-screen quick action** (`UIApplicationShortcutItems`
  "Back up now", type `ua.pp.chds.async.backup-now`; iOS hands it to the scene delegate, Avalonia's internal one without that
  method, so `QuickActions.Install` adds `windowScene:performActionForShortcutItem:completionHandler:` to its class with
  `class_addMethod`, an `[UnmanagedCallersOnly]` function, and calls the completion block; at a cold launch the action is not
  reachable, but the app coming to the front runs every folder anyway) and **`async://sync`** links (the existing URL scheme;
  Shortcuts' *Open URLs*, also in personal automations: arriving home, connecting the charger, a time of day). Both run every
  folder as a request (`SyncAsync`, conditions ignored, like *Sync now*).

**APNs, ready for signing.** The app registers for remote notifications only when the build has the push entitlement
(`ApnsEntitlement.Decide`, from the bundle's `embedded.mobileprovision`, a signed plist searched as text): a profile with
`aps-environment` registers in that environment; a profile without (SideStore/AltStore re-signing with a free account) and the
simulator do not register at all (no error, no prompt; Settings says "not signed for push"); no profile on a device means an App
Store/TestFlight build (Apple removed the profile): production. The token (hex) goes to the server with `PUT /api/sync/push
{type: Apns, endpoint: <hex>, environment: development|production}` once the device runs (again after a restart until the server
took it, and when the token changes). A remote notification (`application:didReceiveRemoteNotification:fetchCompletionHandler:`,
`UIBackgroundModes` remote-notification) with `async: wake` runs `BackgroundPlanner.FoldersToWake` within 25 s (`IosWake.Budget`;
iOS gives 30), then cancels what still runs (it continues later) and answers NewData/NoData/Failed; a `browse` wake goes online for
the web UI's picker for the same time. The overdue alert is an alert push whose text is the app's `Localizable.strings`
(`ASYNC_OVERDUE_TITLE`, `ASYNC_OVERDUE_BODY`): no server text passes through Apple. **Signed vs unsigned:** `Entitlements.plist`
(the Keychain group) for every signed build; `Entitlements.Push.plist` adds `aps-environment` (production) and is used only with
`-p:AsyncPush=true`, which only `scripts/package-ios.sh --signed` passes (ios.yml's signed step; `IOS_PUSH=0`, a repository
variable, builds a signed app without push for a profile that lacks the capability). The unsigned .ipa and the simulator build
never carry it. Push never matters for correctness ("Working without push").

**Not possible on iOS (by design of the system):** running on a fixed schedule; background work after the person force-quits the
app (until it is opened again); background work in Low Power Mode or with Background App Refresh off (except pushes the person
sees and opening the app); more than about 30 s per refresh slot; silent pushes on demand (Apple throttles them, a few per hour
at most, fewer for rarely used apps); waking a sideloaded free-account build from the server (no APNs entitlement). A local
notification cannot run code, so the reminder only tells the person.

**Automation for the smoke test:** `bg` (pending BGTask requests, the requests the plan wants, the applied keys, the last submit
error, pending notification requests with their seconds to go, the conditions, Background App Refresh, the notification status,
push), `bg-simulate refresh|processing` (BGTaskScheduler's private `_simulateLaunchForTaskWithIdentifier:`, only for a request iOS
holds), `bg-run refresh|processing [delay]` (the task's own code path, `IosBackground.RunTaskAsync`, under background time whose
expiry stands for the task's), `bg-due <folder>`, `bg-wake <reason>` (the push handler with a dictionary), `bg-reminder <days>` (the
setting without the permission question), `notify-permission`, `editconditions <folder>`.

**Tests (Linux):** `IosBackgroundTests` (the plan → requests: earliest begin, network, power; `Diff`: unchanged, changed, dropped by
iOS, after a run; which folders a task runs; `Succeeded`; the coordinator against fake BGTaskScheduler and notification center:
nothing before the folder list, a new process submitting nothing, signing out, a task's runs and its re-submission, an expired
task stopping its runs and reporting not done, reminders moved by successes and the setting, a silent push within its budget;
`IosConditions.Map`; `IosWake`; `ApnsEntitlement` on profiles with and without `aps-environment`; `RunKeeper`; the store),
`BackgroundTests` (the shared card and prompt in iOS's words: no distributors, Background App Refresh, Low Power Mode, push
status; headless views at phone size). Server: `ApnsTests`, `ApiPushTests` (below, "Push").

**Verified on the simulator** (`scripts/smoke-ios.sh`, ios.yml, iOS 26.5, iPhone 17; run 44187660063 passed every check,
after 44181103915 (the csproj comment) and 44182159609 (reminders and a test race, below)): the folders' two requests (60 min, network;
power once a folder is charging-only, set in the web UI and shown in the app); the reminder pending in the notification
center 3 days after the folder's last success, moved by the setting, gone with *Never*; no APNs registration without the
entitlement; the conditions from iOS (metered false, the simulator's battery unknown); the push handler answering NewData
within 30 s; the refresh task's code path run with the app in the background, a change made on the server meanwhile arriving,
the task reporting done; opening the app syncing. Screenshots: `docs/screenshots/ios-background-settings-*.png`,
`ios-folder-conditions-*`, `ios-conditions-editor-*`, `ios-notification-permission-*`. **Found on the way:** the simulator
refuses every BGTaskScheduler request (`BGTaskSchedulerErrorDomain` 1, unavailable), so iOS's own launch of a task
(`_simulateLaunchForTaskWithIdentifier:`, which needs a pending request) cannot be tried there: the smoke test runs the task's
code path (`bg-run`) instead, and real slots need a device. iOS keeps **no pending notification requests** for an app without
any authorization (`add` succeeds, the pending list stays empty): hence the provisional authorization at start. A
`content-available` push from `xcrun simctl push` did **not** reach the suspended app in two runs (no "Push: woken" in its log;
an earlier "pass" was the file arriving through the reconnect, now told apart by the app's log line): the push handler is
covered in-process (`bg-wake`), real delivery needs a signed build on a device. A run started under background time keeps the
hub connection alive, so a server change can arrive by the hub event before the task runs (`bg-run … <folder>` marks the
folder due right before its run). Not exercised: a real iPhone, real BGTask slots, APNs against Apple (no account), the quick
action (needs a touch on the home screen), Low Power Mode.

### iOS uploads by the system

A run lasts as long as iOS lets the app run: seconds. So that a first backup gets through, new files of open-layout Backup folders are
given to a **background `NSURLSession`**: iOS uploads them while the app is suspended and wakes it when they are through.

- **The permission (server):** a background task cannot refresh the device's short-lived token, so each file gets a **ticket**.
  `POST /api/sync/folders/{id}/storage/upload-tickets` (device, at most 100 files: stored path, size, mtime, SHA-256) returns them;
  `PUT /api/ticket-uploads` (anonymous, header `X-Upload-Ticket`) takes one file. A ticket is Data Protection sealed, holds for 7 days
  (`UploadTickets`) and allows exactly that path, size and content. Every use checks again that the device is not revoked and has the
  folder, unpaused, not being converted. `.async/` is refused; an existing other file is never replaced (409); the same file again is
  204, as iOS may repeat a request. Nothing is stored about tickets. A server without the endpoint (404/405) means the app uploads as before.
- **The hand-off (client):** `FolderSyncer` offers the **new** files of its plan to `SyncOptions.HandOff` (`GatewayHandOff`) and uploads
  the rest itself. A file handed over is neither sent again nor counted as backed up until it has arrived; the next run records it in the
  sync state (or deletes it again when it was deleted on the phone meanwhile). It may arrive in the middle of a run: whatever was pending
  in a run (`SyncResult.Pending`) stays out of that run's snapshot, sidecars and photo counts, so a snapshot has a photo with its sidecar
  or not at all; a run with nothing but pending files saves no snapshot. Contacts and Calendars folders are not handed over (small files). The body is written
  to a file first, encrypted for Transport/EndToEnd folders; larger files go in parts (below). The tickets come in batches of 1, 2, 4,
  8 files, so that the first upload starts at once. Up to 4 files are read at a time (`ReadAhead`), whichever is ready goes first: PhotoKit takes about half a
  second for each, and one that iCloud has to send does not hold up the others. Without room for a part a large file only *waits*
  (`IUploadHandOff.Waiting`: the run leaves it alone, it is not counted as handed over and stays among the next uploads) and the server is not asked; after 50
  files without room the offer ends. Before 1.14 a run could go through all of the library that way, a request for each video.
- **What goes next is kept** (`NextUploads`, `next-uploads.json` in the folder's state directory; Backup folders with a hand-off): the first 1000 new
  files of the plan the system did not take, written whenever a run offers files, as it uploads, and when it ends or is stopped. The next run offers them
  first (`OpenBackupJob.HandOverNextAsync`), before the library's next slice, the history and the storage's listing, so a wake-up of seconds refills iOS's
  queue. Only a hint: dropped are files that changed or left this device or the folder, and those the sync state or the queue has; the server refuses a path
  that has another file (409), and the comparison decides. A file the system could not take although later ones went (only in iCloud) moves to the end,
  and so do those being read when the run is stopped (`NextUploads.Interrupted`): slower than iOS's half minute, it would stop every run there.
- **Large files go in parts** (over 64 MB; `GatewayHandOff.OfferPartsAsync`), so no limit on the temporary space limits a file. `POST
  storage/ticket-uploads` starts (or continues) an `UploadSession` at the file's **final** path (`ByTickets`: kept 7 days without a new part, not 24
  hours; parts of 32 MB), `POST …/{id}/tickets` gives a ticket per part (part number, size, hash), and the same `PUT /api/ticket-uploads` stores it:
  204, or **201 when it was the last and the file is in place** (`CompleteIfWholeAsync`, one at a time; a file that came there meanwhile stays, 409).
  The phone keeps no record of arrived parts: the server's `receivedParts` says what is missing. One file takes at most half of the room at a
  time (all of it when it is the last one offered), so photos go on beside a long video. While it has parts in the queue it is *pending*; without room its parts wait for the next run.
  The source is read from its start each time (PhotoKit cannot seek); an encrypted one twice (`ContentCipher.EncryptAsync(open, …)`: the
  salt depends on the content, so every part of it fits the others). A server before 1.10 (404) gets files up to 256 MB whole, the run does the rest.
- **TwoWay and Mirror folders** (open layout, not Mirror Download) hand over new files too. A ticket is answered 503 while another device holds
  the folder's lease (iOS tries again); other devices hear of the files with this device's next run.
- **Large downloads** (over 4 MB, TwoWay and Mirror Download; `GatewayDownloads`): `POST storage/download-tickets` gives a sealed ticket per range (`DownloadTickets`, a
  protection purpose of its own; path, size, time, range, device; 7 days), `GET /api/ticket-downloads` answers it while the file is still that
  version (409 otherwise). The syncer reads large files through a stream over `RemoteStorageBackend.ReadThrough`, in stored bytes, so encrypted
  folders need nothing special: fetched ranges first, else the server, and once the app is left (`ISystemDownloads.Leaves`: not on the screen and no
  continued task) it queues the next 32 MB ranges and throws `LeftToSystemException`: the file counts as `Incoming`, stays in `Retry`, and a later run
  continues its partial file. A range is deleted as soon as it was read, those of other versions at the start of a run. Gaps up to 1 MB and
  conflicts are read directly; an open app takes back what iOS has not fetched.
- **Bookkeeping (`Shared/IosUploads.cs`, plain C#, tested) and the space it may take:** `ios-uploads.json` lists what is queued; bodies are in
  `Library/Caches/async-uploads`. At most 500 uploads and 2 GB of bodies, in the background as well: iOS delays an app's transfers the more often it had to
  wake it for them, so a wake-up should leave it as much as possible. None when less than 1 GB is free. A run offers more as soon as a quarter (of what may
  wait now) is free again, and a queue that was filled up starts a run at that point (`_filled`). The list is `ios-uploads.json` plus a line per change in
  `ios-uploads.json.changes`, written whole at the first change after a start and after 1000. When it exists but cannot be read (iOS started the app
  before the first unlock) nothing is queued, swept or written until it can (`Ready`); `IosBackgroundStore` does the same. A body is deleted when its upload ends,
  however it ends, when it is cancelled (Stop by a person, folder paused or removed, sign-out) and after 7 days; `SweepAsync`, 10 s after
  every start, deletes files nothing refers to and forgets uploads iOS no longer has. No answer, or 408, 425, 429, 500, 502, 503, 504: the same task is
  queued again with an earliest begin 1 min to 6 h later (`Retries`). Three refusals in a row (not 404 and 409; an outage
  that outlasted the retries counts once an hour, not per file): the app uploads by itself for an hour. `Tell` puts what iOS did into one line per folder; `TellQueue` says what iOS has left and the free space when the app may be suspended. `TakeFoldersToRun`: also folders with failed uploads or arrived parts run after iOS's events.
- **The session (`Uploads.cs`):** identifier `ua.pp.chds.async.uploads`, not discretionary; *Wi-Fi only* = neither expensive nor
  constrained networks; charging and battery are checked when files are handed over. `handleEventsForBackgroundURLSession` runs the folders
  concerned for at most 18 s: they record what arrived and hand over the next files. A force-quit makes iOS drop the uploads.
- **Photos: the library is read apart from the runs:** PhotoKit tells an asset's files only asset by asset, minutes for a large library.
  `IMediaLibrary.Scan` reads them in batches, the oldest first, and keeps them in `ios-photo-index.json` (less what left the library).
  The agent's `PhotoIndexer` (`SyncAgent.Indexer`) does the reading by itself, in slices of 3 s doubling to 30 s, whenever the app runs:
  after the folder list loads and when a run finds the library incomplete. It needs no network and keeps no run condition (it touches
  nothing on the server). An open-layout Photos run (`OpenBackupJob.LibraryReadElsewhere`) reads at most one batch itself
  (`MediaTree.IsRead`): while the library is not all known it only uploads what is (`SyncOptions.Partial`: deletes and forgets nothing),
  makes no snapshot and reports how far the reading is ("No snapshot yet, the photo library is being read (n of m …)"). The indexer
  runs those folders again as it reads (at most every 20 s) and once it is done; then the run makes the snapshot. A processing task
  stays while the library is being read or a folder runs, until iOS ends it. Without the agent (tests, `OpenBackupJob` alone) the
  run reads in slices itself, as before. Repository-layout folders read the library to its end first, and store an
  index of the finished packs every 10 s (`BackupOptions.CheckpointEvery`), so that a stopped run's data is not sent again.
- **Not proven yet:** the simulator runs the session (CI), but how iOS treats it on a locked iPhone has to be seen on a real one.

## iOS File Provider (task 25)

The person's ASync folders appear in the iOS Files app and every document picker as the location **"ASync — <server host>"**,
files fetched on demand, as Android's documents provider (M4-3) does: Mirror/TwoWay folders through the storage gateway (TwoWay
writable, Mirror read-only), Backup folders as read-only snapshots. Server, Contracts and repository formats are unchanged; the
extension is the device itself (no endpoint, credential or check of its own). Code: `src/ASync.App.iOS.FileProvider/` (the
extension: `Extension.cs`, `ExtensionRuntime.cs`; `Shared/`: plain C# linked into ASync.App.Tests), `src/ASync.App.iOS/FileProviderDomains.cs`
(the app's side), `Shared/IosAppGroup.cs` (what both share), `Shared/IosCoordination.cs` + `Coordination.cs` (NSFileCoordinator
reads), `FileProviderAutomation.cs` (tests).

**The extension:** `ASync.App.iOS.FileProvider.csproj` (net10.0-ios, `IsAppExtension`, `OutputType` Library, iOS 16+), bundle id
`ua.pp.chds.async.fileprovider`, `NSExtensionPointIdentifier` `com.apple.fileprovider-nonui`, principal class
`ASyncFileProviderExtension` (`FileProviderExtensionMain : NSObject, INSFileProviderReplicatedExtension`, exported
`initWithDomain:`), embedded as `PlugIns/ASyncFileProvider.appex` through the app's `ProjectReference … IsAppExtension`. Replicated
(not the older `NSFileProviderExtension`): the system keeps the replica and the materialised files itself, so the extension only
enumerates, fetches and applies changes; iOS 16 is the floor (the app stays iOS 15+; on 15 it registers no domain and Settings says
the location needs iOS 16). **Kept small** for the extension's memory limit: no Avalonia, no agent (only ASync.Client.Core →
Engine, Contracts), `InvariantGlobalization` (no ICU data mapped), `UseSystemResourceKeys`, AOT with the interpreter only for what
AOT cannot compile (`MtouchInterpreter=-all`, as the app), `TrimMode=partial` (the client library's reflection JSON). The catalog's
own cache is 32 MB (the system keeps fetched files; the cache only serves the catalog's internal copies). Its footprint is written
to `fileprovider/footprint.txt` (resident size, peak, managed heap) and measured from the Mac by the smoke test (`footprint` of the
simulator's process). Every callback runs its work on the pool and answers through the completion handler; nothing throws into the
system.

**Sharing between app and extension:**
- **The app group** `group.ua.pp.chds.async` (`com.apple.security.application-groups` in both entitlements files): the store
  (`Library/Application Support/async` of the group's container: identity, token, unlocked keys of end-to-end folders, the sync
  state, bookmarks, app settings) and `Library/Application Support/fileprovider/` (the account file, the signals, the change log,
  the extension's log and footprint, the written-folders note).
- **No store move:** a build with the group keeps its store there from the start; a build without it keeps the store in the
  app's container. (The one-time move of older installs' store into the group was removed in the cleanup series.)
- **The Keychain** needs no move: the device key (Secure Enclave) and the sealing key were made in the app's default Keychain group,
  which is its application identifier `$(AppIdentifierPrefix)ua.pp.chds.async`, the group already in task 21's `keychain-access-groups`.
  The extension lists the same group, so it reads both (queries search every group the process has).
- **Which process signs device challenges: the extension**, with the shared key. iOS starts the extension without the app (usually
  suspended or not running) and an extension cannot wake its app to ask; an XPC service of the app's own would need the app running.
  The key never leaves the Secure Enclave either way, the server sees the same device, and the access token is shared through the
  store's `token.json`, so the two rarely sign in twice.
- **What the app writes for the extension** (`SharedAccount`, `fileprovider/account.json`, atomic renames): device id, server,
  user, "removed" and the folder list as the agent has it, on every change of the account or the list. The extension answers from
  it at once (also offline) and refreshes the list from the server (`GET /api/sync/folders`) when older than a minute; a file of
  another device id (a new enrollment not written yet) is ignored.

**Domains:** iOS adds a new location switched off: the person turns it on once in the Files app (*Browse → ⋯ → Edit*), and
Settings says so while it is off (`FileProviderDomains.DisabledNote`). One `NSFileProviderDomain` per enrolled account, identifier = the device id (32 hex), display name "ASync — <host>",
added by the app once the identity is there (again at every start; `addDomain` of a known identifier is harmless), other domains
removed; signing out removes every domain (and the replica's files), deletes the account file and the change log and starts a new
signal epoch. A revoked device keeps its domain: the root's listing fails with `NSFileProviderErrorNotAuthenticated` and the text
"This iPhone was removed from <user>'s account. Open ASync to enroll it again." (from the app's file, or from the server refusing
the extension's own signature).

**Identifiers** (`FileProviderIds`): the system's root container is the catalog's root (the account's folders); every other
identifier is exactly a `DocumentId` (`f/<folder>[/<path>]`, `b/<folder>`, `s/<folder>/<snapshot>[/<path>]`), so
`DocumentId.TryParse`'s refusals apply (`..`, `.async/…`, other spellings, upper-case snapshot ids) and the catalog's own "root" is
refused (one spelling per item). The working set is a container of its own (below); the trash container is empty (deletions go to
the folder's trash on the server). The extension checks the framework's constants against the spelled-out values at start.

**Items and capabilities** (`FileProviderItems`; a snapshot's directory is shown as "yyyy-MM-dd HH.mm · id": the Files app shows ":"
as "/"): from the catalog's entries: reading for everything; TwoWay files writing,
renaming, reparenting, deleting; TwoWay directories adding sub-items, renaming, reparenting, deleting; a TwoWay folder adding
sub-items only (folders are renamed and deleted in the web UI); Mirror and Backup items reading only (and `fileSystemFlags`
without user-writable), so the Files app greys out the actions and the system refuses them before the extension hears of them. iOS
has no evicting capability (`AllowsEvicting` is macOS only): the system evicts by itself, the person with *Remove Download*. No
trashing capability (no trash container). Versions: content = a hash of size and modification time (a snapshot's file: constant),
metadata = a hash of parent and name; `contentType` from the extension (`UTType`), folders `UTTypes.Folder`.

**Enumeration:** a container's enumerator lists the catalog's whole listing (cached 30 s) in pages of 200 (`FileProviderPages`:
"p1:<offset>"; the system's initial page bytes start at 0) and remembers its first page in the change log. Sync anchors are
"a1:<epoch>:<generation>" (`FileProviderAnchor`) of the signals (below); an anchor of another epoch or a newer generation is
expired (`NSFileProviderErrorSyncAnchorExpired`: the system enumerates again).

**Contents:** `fetchContents` streams the file into a file of the domain's temporary directory (`temporaryDirectoryURL`: the
replica's volume, so the system moves it): a plain file straight from the gateway's response stream, a snapshot's file chunk by
chunk (`SnapshotRangeReader`), never whole in memory, with the `NSProgress` counting bytes and its cancellation stopping the
request. Errors (`FileProviderErrors.Map`): not enrolled / removed / Keychain not reachable → `NotAuthenticated`; no connection,
timeouts, 5xx → `ServerUnreachable`; gone, no longer shared (403/404), an identifier not ours → `NoSuchItem`; a taken name →
`FilenameCollision`; the quota → `InsufficientQuota`; a non-recursive delete of a non-empty directory → `DirectoryNotEmpty`; Mirror,
backups, folder renames → Cocoa's no-permission error (read or write); bad names → Cocoa's invalid name; the system's cancellation
→ Cocoa's user-cancelled; always with the catalog's message as `NSLocalizedDescription`. `DocumentListing.Failure` (new, Client
library only) keeps the exception of a failed listing so its type can be mapped.

**Writes (TwoWay only)** (`FileProviderOperations`, the Android provider's catalog calls): `createItem` → a directory with
`CreateAsync` (kept in the extension until a file goes in, as on Android), a file in one upload with `WriteAsync` under a free name
(" (1)": the system takes the item back with its new name; `MayAlreadyExist` writes over the same name instead, the old content a
version); `modifyItem` → new contents with `WriteAsync` (a version kept), a new name with `RenameAsync`, a new parent with
`MoveAsync` (name first, then the move; a move to another TwoWay folder is a copy and the original into its trash, as on Android);
other fields (dates, tags) accepted as they are; `deleteItem` → `DeleteAsync` (the folder's trash). No lease; conflicts as on
Android. Each write tells the other devices (`POST …/changed`), records the new item in the change log (so it is not reported back)
and, for a folder this iPhone also syncs locally, notes the folder in `fileprovider/written.json` and posts the Darwin notification
`ua.pp.chds.async.fileprovider.changed`: the app, when running, runs the folder at once; otherwise when it next becomes active.

**Change signalling:** the app raises `FileProviderSignals` (`fileprovider/signals.json`: a generation counter, the generation per
folder, the generation of the last folder-list/account change, an epoch) and calls `signalEnumerator(workingSet)` — at most once a
second — when a folder changed: `AgentRuntime.RemoteFolderChanged` (the hub's `folder.changed`; 0 after a reconnect = everything),
the iPhone's own runs (`FolderRan`, including the runs a silent push starts, task 22), and the account or folder list. The system
then asks the working set for its changes since its anchor; `FileProviderChangeLog.ChangesAsync` lists afresh the containers it has
handed out of the folders changed after that anchor (every container when the list or account changed), compares each item's
version with what the system was told (`known.json`), and reports updated and deleted items (a removed directory by its parent;
the system deletes what is below). A listing that fails for any reason but "gone" fails the request: nothing is reported deleted
because the server could not be reached, and the system asks again with the same anchor. Materialised items whose version changed
are refreshed by the system (re-fetched when opened). **Without push** (a sideloaded or unsigned build, or iOS not waking the app):
changes reach the Files app when the app next runs (opening it, a background slot) or when the Files app enumerates a directory
again (opening it); nothing is lost, it is only later.

**Degrading cleanly:** `AppGroupSupport.Decide` at the first touch of the store: no group container (the unsigned .ipa, a
sideloader that strips the entitlements or renames the group, as AltStore does for free accounts), an unwritable one, or a failed
move → the store stays in the app's container, no domain is registered (so iOS never starts the extension), and Settings' About card
shows "The Files app location needs a signed build" (`IPlatformServices.FilesLocationNote`, new, null elsewhere); iOS 15 says it
needs iOS 16. A build that loses the group later (a signed build replaced by a sideloaded one) starts with an empty store and must be
enrolled again: the old store is in a container it cannot reach. **Signed:** both entitlements files carry the app group;
`package-ios.sh --signed` passes the extension's own profile (`ASYNC_IOS_FP_PROVISION` → `AsyncFileProviderProvision`, which the
extension project uses because it treats `CodesignProvision` as a local property); `ios.yml` installs it from the secret
`IOS_FILEPROVIDER_PROVISIONING_PROFILE` (signing stays skipped without all three secrets). The App IDs `ua.pp.chds.async` and
`ua.pp.chds.async.fileprovider` both need the App Groups capability with `group.ua.pp.chds.async`.

**NSFileCoordinator reads of picked folders (task 21's open item):** a folder picked in iCloud Drive or another app's File Provider
is a `BookmarkTree` whose tree is a `CoordinatedTree` (`IosTreeFactory.Coordination`): a file whose URL says it is a provider's
(`NSURLIsUbiquitousItemKey`) and not current (`NSURLUbiquitousItemDownloadingStatusKey` not *Current*: not downloaded, an older
version, or not said) is read through `coordinateReadingItemAtURL` (the provider downloads it first; the file is opened inside the
block and read afterwards); iCloud's older placeholders (`.<name>.icloud`) list as the file they stand for with the provider's size
and time (left out when the provider gives none), a move of one downloads it first, a delete removes the placeholder too. The app's
own Documents is read directly as before.

**Automation (tests only):** `fp-state`, `fp-url`, `fp-ls`, `fp-read`, `fp-write`, `fp-delete`, `fp-signal`, `fp-log`, `fp-open`
(`FileProviderAutomation`): the app reaches its own domain as any app reaches a provider (user-visible URLs and coordinated reads and
writes, which make the system call the extension). `ASYNC_NO_APP_GROUP=1` (only `simctl launch` sets it) runs the app as a build
without the group.

**Tests (Linux):** `IosFileProviderTests` (identifiers both ways and every refusal, unknown items, capabilities per folder kind,
`.async` hidden and versions, pages and anchors, signals, the change log's updates/deletions/expiry/failed listings/learned items,
create/modify/rename/move/delete through the real catalog on local storage with versions and trash, Mirror and Backup refusing
every write, fetches of a 3 MB plain file and a snapshot file with progress and cancellation, the error mapping, the root when
removed or not enrolled, the host's folder list from the app's file and the server, the account file, the app-group decision, the
store's move, its resumption, its fallback, the sealed store read through the moved directory, the coordinated-read decisions and
tree, a picked folder reading through the coordination), `BackgroundTests` (the Settings line on an iPhone without the group).
`scripts/smoke-ios-files.sh` on the simulator: see "Verified on the simulator" below.

**Verified on the simulator** (`scripts/smoke-ios-files.sh`, ios.yml, iOS 26.5, iPhone 17; runs 44258823162 … 44313745951; the last one passed every check of smoke-ios.sh):
the extension embedded (`PlugIns/ASyncFileProvider.appex`: 90 MB in the simulator build, 43 MB with a 30 MB executable in the device build of the unsigned .ipa, which is 47 MB in all); the app first launched as a build without the group
(`ASYNC_NO_APP_GROUP=1`): no domain, the store in the app, Settings' line; launched with it: the app group and the Keychain group
honoured by ad hoc signing, task 21's store moved, the device still enrolled with its folders, the domain "ASync — 127.0.0.1"
registered with a user-visible URL under `Library/CloudStorage`; through coordinated reads and writes from the app (which make the
system call the extension): the root lists the folders, a TwoWay folder its files without `.async`, a 5 MB file fetched through the
extension is byte-identical with async-cli's, a file saved through the provider reaches the server and the other device, a write
into the Mirror folder is refused (nothing reaches the server; the Files app shows the item with an upload error), the Backup folder
lists its snapshot and a file of it reads back, a change made on the server is signalled (the generation moves) and the new content
arrives; signing out removes the domain; the extension's process measured from the Mac: **phys_footprint 41 MB** (footprint 38 MB) after the 5 MB fetch;
`Environment.WorkingSet` answers 0 inside the extension, so its own file only records the managed heap (about 2 MB). Screenshots:
`docs/screenshots/ios-files-root-*.png`, `ios-files-folder-*`, `ios-files-snapshot-*`, `ios-files-settings-unsigned-*`.

**Found on the way** (the runs in order):
- **The pinned SDK did not embed the extension** (run 44259217422): Microsoft.iOS.Sdk 26.5.10315's `GetAppExtensionBundlePath` and
  `BuildAndGetAppExtensionBundlePath` have `Outputs` but no `Returns`, so the app's `_ResolveAppExtensionReferences` got nothing back
  and the app had no `PlugIns/` (dotnet/macios later added `Returns` for exactly this). The app's csproj adds the bundle itself
  when the SDK returns none (`_AsyncEmbedFileProvider`, failing the build without it); drop it once the pinned workload has the fix.
- **iOS adds a new location switched off** (run 44262819265: every request "Sync is not enabled", `NSFileProviderErrorDomain`
  -2011; the extension was never started). A person turns it on in the Files app (*Browse → ⋯ → Edit*); Settings says so while
  `userEnabled` is false. The smoke test keeps it on with `NSFileProviderDomainTestingModeAlwaysEnabled`, which needs the
  `com.apple.developer.fileprovider.testing-mode` entitlement: only the simulator build has it (`Entitlements.Simulator.plist`,
  `-p:AsyncSimulatorTesting=true` from `package-ios.sh --simulator`), and the app sets the mode only when `simctl` passes
  `ASYNC_FP_TESTING=1`. Signed and unsigned builds never carry either.
- **Read-only items cannot be created in the simulator's replica** (runs 44276087993, 44285810184): an item without writing (a file)
  or adding sub-items (a directory) is locked (`m:rwxl` in fileproviderd's log) and the replica, on the Mac's disk, refuses the flag
  ("cannotSetMetadata", POSIX "Operation not permitted"): no Mirror or Backup folder appeared. On the simulator only
  (`Runtime.Arch`), those items are offered as writable and the extension refuses the write itself (not permitted). On a device the
  honest capabilities stay; that the replica locks them there is **not verified** (no device).
- **A fast listing stayed "running" forever** (CI's Linux tests, run 44293065292): `DocumentCatalog.Fetch` started its work with
  `Task.Run` inside `ConcurrentDictionary.GetOrAdd`; a fetch that finished before `GetOrAdd` stored it removed nothing, and every
  later fetch of that directory returned its old listing. The fetch is now registered before it starts (Android benefits too).
- **The domain stayed after signing out** (runs 44285810184, 44293848227, 44302049537): `AgentRuntime.ForgetAsync` stops the device
  before deleting the identity, so no `FoldersChanged` comes after it is gone. New: `AgentRuntime.IdentityChanged`, raised after an
  enrollment and after signing out with the store already up to date (`AgentEnrollmentTests`); the app's side listens to it, takes
  the store (not the signed-in client) as the truth, and does not take an unreadable store (not unlocked since start) for a sign-out.
- A coordinated read of a disabled domain never returned and blocked the automation socket: the automation's coordinated accesses
  are cancelled after 60 s. With the Files app in front ASync is suspended: the smoke test brings it back before each `fp-open`.
- The Files app shows ":" in a name as "/" (the old Mac separator): a snapshot's directory reads "HH.mm" on iOS.
- fileproviderd makes a `.Trash` directory in the replica's root (the system's own; hidden in the Files app).
- Not exercised: a real iPhone, a signed build (no paid account), silent pushes reaching the app (task 22's limit), end-to-end
  encrypted backups through the provider, files above the memory limit's comfort (only 5 MB was fetched).


**Not done / limits:** search and recents in the Files app (the Android provider has them: an `NSFileProviderSearching`-style
search needs iOS 17's search API), thumbnails (`NSFileProviderThumbnailing`), the extension's own pins/offline sets, an end-to-end
plain layout (none exists), sharing to other apps by link. A save while the server cannot be reached stays pending in the system
(it retries `createItem`/`modifyItem` later) rather than failing at once as on Android.

## Background work and wake-ups (M3–M4)

Implemented: the desktop agent service ("Agent service and control channel"), the server's overdue detection and alerts
(below), Android's WorkManager work, foreground service, battery prompt, local reminder and UnifiedPush ("Android
background work (M4-2)"), MediaStore content triggers (task 19), iOS's BGTaskScheduler tasks, background time around runs,
local reminder, quick action and APNs handling ("iOS background work (task 22)"), and the server's UnifiedPush and direct APNs
wake-ups ("Push"), and the PhotoKit, Contacts and EventKit change observers while the iOS app runs (tasks 23, 24). Planned: FCM, the relay.

- **Desktop:** the agent runs as a systemd unit, a launchd agent, or a logon task / Windows Service (implemented).
  The desktop app talks to it over the named pipe or Unix socket. The CLI container runs the same agent.
- **iOS** (silent push alone is not reliable, so several mechanisms are layered; task 22):
  - `BGAppRefreshTask` and `BGProcessingTask` run the due folders; both require the network; charging-only
    folders have a processing task of their own on external power (iOS has no Wi-Fi requirement: the run checks it and waits).
  - `beginBackgroundTask` keeps a run going for a while after the app leaves the screen; resumable transfers continue at the
    next run. New files of Backup folders go to a background `URLSession` (see "iOS uploads by the system").
  - Silent pushes wake the app when the server sends APNs itself (`Push__Mode=Direct`, a signed build); through the relay
    later. Apple throttles them and drops them if the app was force-quit.
  - A visible notification: the local reminder, and the server's overdue alert push (`loc-key`).
  - Opening the app (and the "Back up now" quick action or `async://sync`) runs every folder.
  - New photos while the app runs: a `PHPhotoLibraryChangeObserver`, debounced, runs the Photos folders (task 23); changed
    contacts or events: `CNContactStoreDidChange` / `EKEventStoreChanged`, debounced the same way, run the Contacts or Calendars
    folders (task 24).
  - A sync the person starts goes on after they leave the app: iOS 26's `BGContinuedProcessingTask`.
- **Android:** WorkManager with constraints, a foreground service during large transfers, and UnifiedPush
  (implemented, M4-2). FCM high-priority data messages for Google Play builds are planned (no Play/Firebase account yet).
- **Server scheduler:** knows each device's expected schedule and alerts the person after a grace period
  (implemented: "Overdue detection and alerts"). Since M4-2 it also wakes overdue devices that registered a UnifiedPush
  endpoint (through the relay for APNs/FCM later).

### Working without push

Push is an optimisation, never a requirement. Every platform must back up on its own schedule with
`Push__Mode=None`, with no relay, and with the relay down; a push only makes a due run start sooner.

- **iOS** (task 22, all implemented as listed):
  - `BGProcessingTask` (network, and power for charging-only folders) and `BGAppRefreshTask` for the due folders,
    re-submitted after every run. An unsigned/sideloaded build has no APNs at all and relies on exactly these.
  - Background time (`beginBackgroundTask`) around runs, and a background `URLSession` for new files of Backup folders ("iOS uploads by
    the system").
  - A local "nothing synced for N days" notification, rescheduled after each successful run. It fires only when runs have
    stopped, and needs neither the server nor a push.
  - "Back up now" from Shortcuts automations (when charging, on arriving home, at a time of day) through the `async://sync`
    link (App Intents cannot be built from .NET), and as a home-screen quick action.
  - Opening the app runs every folder; while open, due folders run.
  - Small, resumable work units: a slot that ends stops the run cleanly (*Deferred*), and uploads and downloads continue
    where they stopped ("Large files").
- **Android:**
  - WorkManager periodic work with network and charging constraints.
  - MediaStore content-trigger jobs, so new photos start a run without polling.
  - A foreground service for large transfers.
  - A prompt asking for the battery-optimisation exemption, since some vendors otherwise stop periodic work.
  - UnifiedPush where a distributor is installed. It needs neither our relay nor Google.
  - A local "nothing synced in N days" notification, moved on after each successful run.
  (All implemented in M4-2 except the MediaStore triggers, which come with photo backup.)
- **Server:** overdue detection alerts the person (webhook, ntfy or e-mail), not the device. It works from
  what devices already report (`FolderDevice.LastSyncAt`), so it needs no push channel at all.

- **Due wakes (iPhones):** every alert scan queues a silent `due` push for devices with APNs, app 1.10 or later, that did not sync a folder for its interval
  (at least 30 min; not paused or charging-only ones; `PushService.IsDue`), at most every `Push__DueMinutes` (60). The app runs what a refresh
  task would. Android needs none: WorkManager runs due folders.
- **Is it really connected?** (`IDeviceLiveness`) An app iOS suspended counts as connected until the hub's timeout (30 s). Before *Sync now*, a change
  wake or a due wake relies on the connection, the server asks it (client result `ping`, 3 s; an app without it answers with an error at
  once, which counts) and pushes when nobody answers.

### Overdue detection and alerts

Implemented in `ASync.Core/Alerts/AlertRules.cs` (pure rules, unit-tested with a fake clock) and
`ASync.Api/Services/Alerts/` (`AlertMonitor`, `AlertService`, `AlertSender`, `AlertMessages`), run by
`AlertScheduler` every `Alerts__PollSeconds` (300). It reads only what devices and maintenance runs already
report, so it needs no push channel, no relay and nothing on the device.

- **Rules** (per person; `AlertSettings` overrides the server's `Alerts__*` defaults):
  - *grace* = max(`MinimumGraceMinutes` (240), folder interval × `GraceFactor` (3)).
  - **Overdue:** an attached, unpaused, unrevoked device has had no successful run for longer than the grace,
    counted from the later of its last success and `AttachedAt` (attaching or resuming restarts the clock; a
    device that never synced counts from attaching).
  - **Failing:** the last run failed, and either `FailureThreshold` (3) runs in a row failed or the streak began
    longer than the grace ago. Failing wins over Overdue.
  - **CheckFailed / PruneFailed:** a Backup folder's last check or prune failed (results from "Prune and check").
  - **QuotaWarning / OverQuota** (gap item 7): per limit (the person's own, and their share of each shared back-end
    with a limit), from the stored usage: over it, or at `Quotas__WarnPercent` (90) of it. Separate subjects, so going
    over is announced even after the warning; while over, an open warning closes quietly.
  - **StorageFailing** (gap item 7): a back-end whose last `Health__FailuresBeforeAlert` (2) connection tests failed.
    A person's own back-ends alert them; shared ones alert every admin. A working test resolves it ("works again").
  - Time before the server process started (`ServerStarted`) does not count towards a *new* Overdue incident:
    devices cannot sync while the server is down, so a restart must not raise a wave of alerts. Open incidents
    stay open.
- **Incidents** (`IncidentTracker`): at most one open per subject: folder + device for Overdue/Failing (one can
  turn into the other without a new alert), folder + kind for check and prune, the limit (`all` or a back-end) for
  quota kinds, the back-end for StorageFailing. A problem that is gone resolves the
  incident. If its subject is no longer watched (device detached, paused or revoked, folder not a Backup any
  more), or it was never announced (it lasted less than a scan), it closes quietly.
- **Messages** (`AlertDispatch`): at most one per person and scan, covering every folder: new problems,
  problems back to normal, and everything still open. Open problems are repeated only as a reminder every
  `ReminderHours` (24; 0 = never) after the last message. With no enabled channel a message is settled at once
  (incidents still show in the web UI). A message counts as delivered when one channel took it; if none did, the
  next try waits `Alerts__RetryMinutes` (15).
- **Channels** (`AlertSender`): webhook (JSON POST of `AlertPayload`, documented in README "Alerts", with an
  optional `Authorization` header), ntfy (its JSON publishing API: topic, title, message, priority, tags, click;
  optional bearer token) and e-mail (MailKit, through the server-wide `Smtp__*` settings; a per-person address).
  Bodies are buffered with a Content-Length. Secrets (the webhook's Authorization, the ntfy token) are
  write-only and protected like storage settings; "Send test" may reuse the stored ones.
- **SSRF:** webhook and ntfy addresses are user-supplied. Only absolute http(s) URLs are accepted, the
  `alerts` HTTP client follows no redirects and gives up after 10 seconds. Like storage back-ends (see
  "Storage back-ends"), they can still point at hosts on the server's own network: a known gap, fine for
  self-hosting with trusted users.
- **API** (people only, `AlertsController`): `GET/PUT /api/alerts/settings`, `GET /api/alerts/incidents?days=7`
  (open ones plus those resolved in the last days), `GET/POST /api/alerts/channels`, `PUT/DELETE
  /api/alerts/channels/{id}`, `POST /api/alerts/channels/test` (unsaved settings) and
  `POST /api/alerts/channels/{id}/test`.
- **Devices** (`GET /api/sync/folders/alerts`, device token): the open incidents of the device's folders: Overdue and
  Failing of this device, CheckFailed and PruneFailed of the folder. The agent adds them to its status, so the apps
  show "Overdue (server): …" next to the folder.
- **Web UI:** an *Alerts* page (open problems, channels with "Send test", the rules, recently fixed problems)
  and on the *Folders* page an Overdue/Failing pill per device plus a notice linking to the Alerts page.

## Push (M4)

APNs and FCM only accept pushes signed with the keys of whoever publishes the app. The keys for our apps
(`ua.pp.chds.async`) stay with us, so other people's servers reach their devices through a relay that we
host.

```
device ──push token──► its ASync server ──POST /v1/wake──► relay ──► APNs (iOS) / FCM (Android)
```

**The relay is minimal and stateless:**
- One endpoint, `POST /v1/wake {platform, token, kind}`, where `kind` is `silent` or `overdue`.
- No database, no accounts and no registration of servers.
- The payload is only "wake". The overdue notice uses a localized string built into the app (`loc-key`), so
  no user data or server text passes through.
- A push token only works for our app, so a leaked token can only wake that app. Rate limits per token and
  per IP (and Cloudflare rate-limit rules) cover that.
- Later, only if abuse happens: automatic per-server keys, or tokens sealed by the relay.

**Push messages:**
- **iOS silent:** `apns-push-type: background`, priority 5, `content-available: 1`, `{"async":"wake","reason":…}`. Apple
  throttles these.
- **iOS overdue:** `apns-push-type: alert`, priority 10, `title-loc-key`/`loc-key` (`ASYNC_OVERDUE_TITLE`/`ASYNC_OVERDUE_BODY`,
  the app's `Localizable.strings`), also `content-available` so the app may run.
- **FCM:** high-priority data messages through the HTTP v1 API, authenticated with an OAuth token from the
  service-account JSON.

**Two implementations of the same protocol:**
1. **`relay/cloudflare-worker/`**: about 150 lines of TypeScript on the free Cloudflare Workers tier. This is
   our hosted relay, at e.g. `push.chds.pp.ua`.
   - Apple's push service requires HTTP/2. Before building, test that a Worker can deliver to APNs
     (`@fivesheepco/cloudflare-apns2` claims it can).
   - If it can't, host the .NET relay on Google Cloud Run's free tier instead.
2. **`ASync.Push`** (a .NET library) **plus `ASync.PushRelay`** (that library behind the same endpoint, as a
   Docker image). The server also uses `ASync.Push` directly ("direct mode").

**Server setting: how this server sends pushes**

| `Push__Mode` | Who uses it | Needs |
|---|---|---|
| `Relay` (planned default from M4) | Self-hosters using our published apps | Nothing. `Push__RelayUrl` defaults to our relay |
| `Direct` | Self-hosters who build the apps under their own bundle id | Their APNs `.p8` key, Key ID, Team ID and bundle id; FCM service-account JSON |
| `Relay` + custom `Push__RelayUrl` | Self-hosters with their own builds and several servers | Their own relay: deploy the Worker (free Cloudflare) or the `async-push-relay` container |
| `None` (the default, and the only mode until M4) | Anyone who wants no outside service involved | Nothing. The server sends no wake-ups; devices rely on their own scheduling and the person gets overdue alerts (see "Working without push") |

Today `PushSettings` reads `Push__Mode`: **`UnifiedPush` is the default**; `None` sends nothing; **`Direct` sends UnifiedPush
and APNs** (task 22, below) when `Push__Apns__*` is complete, else UnifiedPush only with a warning; `Relay` acts as
`UnifiedPush` with a warning (the relay is not built: it needs our hosted service and our Apple/Firebase keys), as does an
unknown value. FCM is not built (no Firebase account). The default changed from `None` because UnifiedPush involves no
service of ours: the server only posts to an address the person's own phone registered, from a distributor they
installed; a phone without one is never contacted.

**UnifiedPush** (F-Droid and de-Googled Android) never uses a relay: the server posts straight to the
device's distributor endpoint (for example ntfy). Implemented in `ASync.Api/Services/Push/`:
- **Registration:** `PUT /api/sync/push {type: UnifiedPush, endpoint}` / `GET` / `DELETE` (device token,
  `PushController`); absolute http(s) URLs only, no user info, ≤ 2000 characters. People see `DeviceDto.Push`
  (`DevicePushDto`: type, the endpoint's host only, registered, the last wake and its error, whether the server sends)
  and can `POST /api/devices/{id}/push/test` (*Send wake-up* on the Devices page).
- **When:** `folder.changed` (a device's `changed`, a restore in the web UI) queues a wake for each member that takes
  changes (TwoWay, Mirror Download), is not paused and is not the origin (`PushQueue.FolderChanged`); it is sent only if
  that device has **no live hub connection** (`DeviceConnections.IsConnected`: connected devices get the event). The
  alert scan queues a wake for every device with an open **Overdue** incident. Browsing an asleep device's folders sends a
  `browse` wake directly, not queued (see "Web UI: browsing a device's folders"). *Sync now* in the web UI for an offline device
  sends a `sync` wake directly (forced), which runs **every** folder of the device: a `changed` wake runs only folders that
  download (`BackgroundPlanner.FoldersToWake`), so a Backup folder's Sync now did nothing before 1.4. Apps before 1.4 do not know
  `sync` (iOS took it for `changed`), so `PushService.SyncNowReason` sends them `test` instead, by the device's `AppVersion`.
  `PushThrottle`: at most one change wake per
  device per `Push__ChangedSeconds` (60), one overdue wake per `Push__OverdueHours` (6), one browse wake per 20 seconds,
  the test always.
- **How:** requests only queue (`PushQueue`, bounded, drops the oldest); `PushDispatcher` (hosted) sends one at a time
  with `PushService.WakeAsync`: a POST of `{"async":"wake","reason":"changed|overdue|test|browse|sync"}`, for `sync` also `"folder":7,"ignore":"wifi,charging"`
  (`SyncNowWake`, since 1.8: the app runs that folder as a person's request; without it, from older servers, or in older apps, every
  folder runs as its conditions allow) (no user data; `TTL` and
  `Urgency: high` headers that Web Push servers understand), Content-Length, through the `push` HTTP client: no
  redirects, `Push__TimeoutSeconds` (10). The outcome is stored on the device; 404/410 (the distributor dropped the
  registration) removes the target. **SSRF:** the same stance as alert webhooks: the address comes from the person's own
  device, http(s) only, no redirects, a short timeout; it can still point into the server's network (a known gap, fine
  for self-hosting with trusted users). No encryption of the body (RFC 8291) yet: it carries nothing to protect.
- **Tests:** `PushTests` (fake HTTP and clock: who is woken, validation, the POST, throttling, live connections, gone
  endpoints, `None`, revoked devices), `AlertTests` (overdue devices queued each pass, none once recovered),
  `ApiPushTests` (registration through the real server, the owner sees only the host, the test wake, other people get
  404; run conditions set by person and device); the role-separation tests cover the new endpoints by themselves.

**What our hosted relay needs:**
- An Apple Developer account and an APNs `.p8` key for `ua.pp.chds.async`.
- A Firebase project and its service-account JSON.
- A Cloudflare account (free) and a DNS name.

**APNs in `Push__Mode=Direct`** (task 22, `ASync.Api/Services/Push/Apns.cs`): for self-hosters who build and sign the iOS app
under their own account (APNs accepts only the signer's key). Settings: `Push__Apns__KeyFile` (the `.p8`) or `Push__Apns__Key`
(its PEM), `Push__Apns__KeyId`, `Push__Apns__TeamId`, `Push__Apns__BundleId` (default `ua.pp.chds.async`); a missing or unreadable
key is a startup warning and no APNs pushes (`ApnsOptions.FromConfiguration`). A device registers `PUT /api/sync/push {type: Apns,
endpoint: <hex token>, environment}` (`PushTargetRequest.Environment`, additive; `PushTargetType.Apns`, stored by name in the
existing `PushType` column, so no migration); the target is stored as `production:<hex>` or `sandbox:<hex>` (64–200 hex digits,
lower case), people see only "APNs" or "APNs sandbox" (`DevicePushDto.Host`), `Enabled` says whether this server sends it, and a
server without Direct keeps the token and skips its wakes with that reason. `ApnsSender` (a singleton: it keeps the provider
token): an ES256 JWT (`{alg, kid}`, `{iss: team, iat}`, P1363 signature), reused for 40 minutes and made again after
`ExpiredProviderToken`/`InvalidProviderToken`; `POST https://api.push.apple.com/3/device/<token>` (or `api.sandbox.push.apple.com`)
over HTTP/2 exactly (the `apns` client: `SocketsHttpHandler`, several HTTP/2 connections, no redirects, `Push__TimeoutSeconds`),
headers `authorization: bearer`, `apns-topic`, `apns-push-type`, `apns-priority`, `apns-expiration` (a day), `apns-collapse-id`.
**410 Unregistered drops the token** (the app sends its new one at its next start); other answers are recorded with Apple's
`reason` and a hint (`BadDeviceToken`: the other environment; `DeviceTokenNotForTopic`: the bundle id). Throttling, live
connections and the queue are the UnifiedPush ones. Tests: `ApnsTests` (settings, validation, storage and what people see, the
JWT verified with the public key, the request's version, path, headers and both payloads, 410 and 400, the token's reuse and
renewal), `ApiPushTests` (a token through the real server, not sent without Direct). Not tried against Apple itself (no account).

If the relay is down, devices still run their own scheduled background tasks; only server-triggered
wake-ups are missed. The same holds with `Push__Mode=None`: see "Working without push" above.

## Extra data sources (M4)

- A data source feeds the normal chunk, upload and snapshot pipeline as a read-only `ILocalTree`: `BackupRunner`, `BackupJob`,
  retention, prune, check, the web snapshot browser and `async-cli restore` need nothing new.
- **Contacts and calendars (task 20):** vCard 4.0 and iCalendar snapshots in Backup folders of kind Contacts and Calendars, chosen per
  device like the albums; restore is an import. See "Contacts and calendars (task 20)" below.

### Photos and videos (task 19)

Asked for: "back up photos and videos, choosing all photos or specific albums from the web". Agreed with the person: a Backup
folder of `Kind = Photos`, each device in it with a media selection instead of a local path, originals as they are with a JSON
sidecar each, a stable readable tree, iOS (PhotoKit, task 23: "iOS photos" below) without server or format changes. Code: `ASync.Contracts/Media.cs`,
`ASync.Client.Core/Media/` (`MediaLibrary.cs`, `MediaLayout.cs`, `MediaTree.cs`, `MediaRestorer.cs`), the Android head's
`AndroidMedia.cs`, `ASync.Api/Services/DeviceListService.cs`, `Controllers/DeviceListsController.cs`, the web UI's
`components/SelectionFields.tsx`, the app's `SelectionViewModel` / `Views/SelectionView.axaml`.

**Model** (migration `PhotosMediaSelection`; see "Data model"):
- A Photos folder is a Backup folder like any other (any encryption, its retention, prune and check, recovery key). Several
  devices can share one; each device's snapshots are their own source (`Source` = the device id), as for files.
- `FolderDevice.MediaSelectionJson` (a `MediaSelectionDto`: `all`, or `albums` = stable album ids with the names they had when
  chosen; filters `since` (taken on or after, UTC), `includeVideos`, `includeScreenshots`) replaces the local path, which is stored
  empty. `AttachDeviceRequest.Media`, `UpdateDeviceFolderRequest.Media`, `DeviceCreateFolderRequest.Media`,
  `DeviceJoinFolderRequest.Media`; null keeps the saved selection (everything for a new membership). `FolderService.ApplyPlace`
  validates: at least one album when not `all`, at most 500, ids and names up to 200 characters.
- **Phones only:** `FolderService.HasPhotoLibrary` (platform Android or iOS) for attaching, joining and creating with a first device;
  a computer gets "Only phones back up their photos…" (400). A computer backs up a Pictures folder as files.
- What the last successful backup holds: `FolderDevice.MediaPhotos`, `MediaVideos`, `MediaBytes`, from `SyncReportRequest.Media`
  (`MediaCountsDto`), shown as `FolderDeviceDto.MediaCounts`.
- The last album list a device reported: `Device.MediaAlbumsJson` (`MediaAlbumDto`s: id, name, photo and video counts, path; at most
  2000), `MediaAlbumsAt`, `MediaAccess`. Names and counts only: no file names, no photos.

**Album lists for the web UI** (`GET /api/devices/{id}/albums` → `DeviceAlbumsDto {live, albums, access, reportedAt, message, photos,
videos}`; people only, owner only (404), rate-limited like browsing): the same mechanism as task 17's browsing, a SignalR client
result (`albums`, `MediaAlbumsRequest` → `MediaAlbumsReply`) on the device's newest connection, 10 seconds, an asleep phone woken
with the `browse` push first (30 seconds for it to connect). **Decision: the same switch as browsing** ("Allow browsing folders from
the web" now covers the albums too) rather than a sibling: both show the owner names on their own device, both answer only while
online, and one switch is easier to understand ("the web UI may look at this device"). The device's `DeviceBrowseState.Media` (a
`MediaAccess`: Full, Partial, None, Unsupported; null from older apps) says whether to ask. What the device answers is stored on the
device row; when it cannot be asked (offline, not woken, turned off, an older app, no answer, a failure) the stored list is returned
with `live: false` and the reason in `message`. Devices also report their list after every Photos backup (`PUT /api/sync/media/albums`,
device only; only with browsing allowed), so a phone that is never online while the web UI is open still has one. Refusals store
nothing.

**What is stored — the permanent layout** (`MediaLayout`, `MediaSidecar`; **part of the repository format**: change only with a new
sidecar `format` and a reader for the old one). Inside the snapshot of a Photos folder:

```
<yyyy>/<MM>/<stem>~<short id>.<ext>          the original, its bytes as the library gives them (no re-encoding)
<yyyy>/<MM>/<stem>~<short id>.<role>.<ext>   further resources of the same asset (iOS: live, edited, raw; none on Android)
<yyyy>/<MM>/<stem>~<short id>.json           the sidecar
```

- Year and month of the date taken, else of the modification time, **in UTC** (a phone changing time zones never moves a file).
- `stem`: the original file name without its extension, made safe for every file system (`/ \ : * ? " < > |`, `~` and control
  characters → `_`, trailing dots and spaces removed, at most 80 characters, `asset` when nothing is left). `ext`: the original's
  extension in lower case (letters and digits, at most 10), or none. `short id`: the library's id for file names (Android: MediaStore's
  `_id`, prefixed `<volume>-` off the primary volume; iOS: the local identifier), letters, digits and `-` kept, others `_`, at most 80.
  The `~` before it is the last one in the name. Two `IMG_0001.JPG` never collide.
- Albums are **not** directories: an asset is stored once however many albums it is in (iOS) and its sidecar lists them. Android keeps
  a photo "in two albums" as two files (two assets): their bytes are stored once by the deduplication (same chunks), each with its own
  sidecar. A renamed photo is a new path with the same chunks: nothing is uploaded again but its sidecar.
- **Sidecar, format 1** (UTF-8 JSON, indented, fixed field order and invariant formats, so an unchanged asset gives byte-identical JSON
  that is stored once): `format` (1), `source` (`android-mediastore`; later `ios-photokit`), `id` (the full asset id, Android
  `android:<volume>:<_id>`), `kind` (`photo` | `video`), `fileName` (the original name), `mime`, `size` (bytes of all resources),
  `taken` (ISO 8601 UTC with milliseconds; absent when unknown), `modified`, `width`, `height`, `durationMs` (videos), `location`
  (`{latitude, longitude}`, 7 decimals; only when known), `favourite`, `screenshot`, `relativePath` (Android: `DCIM/Camera/`, where a
  restore puts it back), `albums` (`[{id, name}]`), `resources` (`[{role, file, size, mime}]`: `original` first; `file` is the name
  beside the sidecar). Readers ignore fields they do not know (fields can be added within format 1) and refuse a higher format.

**Running** (`MediaTree`, `SyncAgent.RunFolderAsync`): a Photos folder's run is the normal `BackupJob` with a `MediaTree` over the
device's `IMediaLibrary` and the membership's selection instead of `LocalTrees.Open(localPath)`.
- The tree lists the selection once, when first used (`MediaFilter.Includes`: albums, `since`, videos, screenshots); each asset's
  files are entries with the asset's size and modification time, so **unchanged assets (same path, size and time) are taken from the
  parent snapshot without being read** (`BackupRunner`'s usual rule). Sidecars are generated when read and always read
  (`ILocalTree.AlwaysRead`, a new optional member: album, favourite or location changes do not change an asset's size or time); an
  unchanged sidecar counts as unmodified and dedups to the stored blob. The tree is read-only (writes throw), never watched, and
  `Exists()` is false without permission, with `UnavailableReason` saying so (the run fails with that message, nothing is written).
- The run's message has the counts ("Snapshot 1a2b3c4d: 1204 photos, 37 videos (6.1 GB), 3 new, …"; with partial access "of those
  this phone lets ASync see"), the report carries them (`SyncReportRequest.Media`), and the albums are reported afterwards.
- A photo deleted on the phone is simply not in the next snapshot: older snapshots keep it as long as the folder's retention does.
- **No empty snapshot over a good one** (`BackupJob`): when the library shows nothing of the selection while this device has an
  earlier snapshot (the album wiped or moved, the access narrowed to "Select photos" with nothing picked), the run fails with "No
  snapshot was made: the last one keeps them" instead of writing an empty snapshot. Found by the smoke test: wiping an album
  trips the content trigger, and the empty snapshot it made became the newest, so "restore the newest" restored nothing (and
  retention would eventually have forgotten the good ones). The failure is reported like any other (Failing alerts follow).
- **Background (Android):** `BackgroundPlanner.Plan`/`FoldersToWake` take Photos folders although their local path is empty
  (`HasPlace`); so they have their periodic job with the run conditions as before. New photos start a run through
  `MediaTriggerWorker` (`media-trigger`): a one-time WorkManager job with content-URI triggers on MediaStore's image and video
  collections (descendants included), a 5-second update delay (a burst of photos is one run) and at most 60 seconds, plus a
  network constraint. It runs every unpaused Photos folder as an automatic run (`RunAutomaticAsync`: the run conditions apply; a
  Wi-Fi-only folder on mobile data waits for its periodic job), then appends the next trigger after itself (a content trigger fires
  once). It exists while there are Photos folders and ASync may read photos (`BackgroundWork.EnsureMediaTrigger`, on every folder
  list change, permission change and after each trigger).

**Android** (`AndroidMediaLibrary`, `AndroidPhotoAccess`):
- MediaStore's Files collection of every external volume (`MediaStore.getExternalVolumeNames`), images and videos, not pending:
  `_id`, name, type, size, `date_modified` (seconds → ms), `datetaken`, bucket id and name (the album), width, height, duration,
  `relative_path` (Q+), `is_favorite` (R+). Screenshots: the bucket "Screenshots" or a `Screenshots` directory in the relative path.
  Albums are the buckets with their photo and video counts.
- Bytes come from `openInputStream` on the image's or video's content URI, through `MediaStore.setRequireOriginal` when
  ACCESS_MEDIA_LOCATION is granted: without it Android removes the location from what an app reads and the backup would not be the
  original. Motion photos (Google, Samsung) are one JPEG with the video inside: one resource, kept whole.
- The location in the sidecar is read from the EXIF (`ExifInterface`) of photos only, cached per asset version for the process.
- **Permissions:** READ_MEDIA_IMAGES and READ_MEDIA_VIDEO (13+); READ_EXTERNAL_STORAGE before (its `maxSdkVersion` raised from 29 to
  32 for this); READ_MEDIA_VISUAL_USER_SELECTED (14+, **partial access**: "Select photos" lets ASync see only the chosen ones, which
  are all a backup then holds; the app and the web UI say so and offer "Allow all" in the app's settings); ACCESS_MEDIA_LOCATION
  (asked with them, no dialog of its own). All files access also shows everything (Full). `AndroidPhotoAccess.Access` is asked
  before every run; the dialog's answer (`MainActivity.OnRequestPermissionsResult`, code 3) and coming back to the front raise
  `Changed`.
- **Restore into the library** (`MediaRestorer`, control op `restore-media {folderId, snapshot?}`, the card's *Restore into the
  library…*, which first offers the folder's snapshots, newest first, this phone's newest preselected: control op
  `media-snapshots` → `MediaSnapshotDto {id, shortId, time, device, mine, files}`; an older one brings back what was deleted since,
  another phone's snapshot restores that phone's photos here): needs full access (to see what is there). It walks the snapshot's sidecars; an asset is already there when the library
  has the same id with the same size, or an asset of the same size **in the same place** (relative path) with the same SHA-256 (a
  copy in another album does not count, or the album would stay without its photo); otherwise its original is streamed out of the
  snapshot (`SnapshotFileStream`, one chunk in memory) into a MediaStore insert at its `relativePath` (else `Pictures/<album>/`,
  `Movies/<album>/` for videos; a path the collection refuses falls back to `Pictures/ASync/`), with its name, type, date taken and
  favourite, `IS_PENDING` while it is written (deleted again on a failure). It runs in the agent; `AgentStatusDto.MediaRestore`
  (done of total, restored, skipped, the current name; the message at the end) is shown on the card with a bar. A restore's inserts
  trip the media trigger: the next backup finds them unchanged in content (deduplicated).
- `async-cli restore` of a Photos folder (through the server, or offline with `--repo` and the recovery key) writes the tree as it
  is: plain originals and sidecars, by year and month. The web snapshot browser shows the same tree and downloads originals (no
  thumbnails yet).

**App** (`SelectionViewModel.ForPhotos`, a dialog overlay like the folder picker; Back closes it): first, while ASync
may not read photos, one screen on why it asks and what it reads (originals as they are, never changed or deleted, only to the own
server's storage; the location only with the permission; Android 14's "Select photos" explained), *Allow access to photos and
videos* (the system's dialog) and *Open the app's settings*; then *All photos and videos* or *Chosen albums* (the phone's own list
through the control op `media-library`, with counts; albums chosen before that the phone no longer lists are kept, not dropped),
*Videos too*, *Screenshots too*; a partial-access notice with *Allow all photos…*; a no-location notice. The folder card of a Photos
folder shows "Photo library: <selection>", the last backup's counts and bytes, an access notice and pill ("No access"), *Back up
now*, *Photos…* and *Restore into the library…* (no folder buttons). *New folder* on a phone offers *Photos & videos* (a Backup
folder named "Photos" in `photos` unless typed otherwise, its selection from the same screen, no local folder); *Add to a folder*
offers the owner's Photos folders on a phone only. Control ops (protocol 1): `media-library`, `set-media {folderId, media}`,
`restore-media`, and `join-folder` with `media` instead of `path`.

**Web UI:** the folder form's type picker has *Photos & videos* (Backup, `kind: Photos`, a hint on how phones are added); the device
form of a Photos folder lists phones only and shows the media selection instead of the path: *All photos and videos* or *Chosen
albums* — the picker asks the device for its albums (live pill, or "Reported 2 h ago" with the reason; Refresh; albums chosen before
and no longer listed kept and marked), *Taken since*, *Videos too*, *Screenshots too*; the Folders page shows what each phone backs up
and the last backup's counts and bytes.

#### iOS photos (task 23)

The iPhone backs up its photo library exactly as Android does, with the same server, Contracts, selection, tree, sidecar format
(`source` = `ios-photokit`), `MediaTree`, `MediaRestorer`, album hub request and `PUT /api/sync/media/albums`, and the same
`SelectionViewModel`/`SelectionView`. Code: `src/ASync.App.iOS/PhotoLibrary.cs` (PhotoKit: `PhotoKitBridge`, `IosPhotoAccess`,
`IosPhotos`), `Shared/IosPhotos.cs` (everything that decides: `IPhotoKit`, `IosPhotoMapping`, `IosMediaLibrary`,
`IosRestorePlan`, `PhotoReadStream`, `PhotoChangeDebouncer`, `IosPhotoSettings`; linked into ASync.App.Tests), `Shared/IosPhotoTexts.cs`,
`PhotosAutomation.cs` (tests only).

**The thin interface.** `IPhotoKit` is PhotoKit without decisions: the authorization, `Assets()` (PHAsset.fetchAssets of images and
videos, hidden ones and a burst's other photos excluded, PhotoKit's defaults), `Resources(id)` (PHAssetResource, the size through KVC
`fileSize`, null where it is missing), `Albums(smartSubtypes)` (every `.album` collection and the smart albums of those subtypes, with
their members), `Read` (PHAssetResourceManager.requestData: pieces on PhotoKit's queue, then done with an NSError's domain and code),
`CreateAsync`/`AddToAlbumsAsync` (one performChanges each). `IosMediaLibrary : IMediaLibrary` maps it, so all of it is tested on Linux
against `FakePhotoKit`; only `PhotoKitBridge` runs on a Mac.

**Mapping** (`IosPhotoMapping`):
- **Ids:** the sidecar's `id` is `PHAsset.localIdentifier`; the short id for file names is it with `/` → `_`
  (`8A4D…-…/L0/001` → `IMG_0001~8A4D…_L0_001.heic`). `relativePath` stays empty (iOS has no places).
- **Albums:** user albums (PHAssetCollectionSubtype regular, synced event/faces/album, imported; also albums inside folders) by their
  local identifier, listed even when empty; **smart albums** that have something in them, with **stable ids of their own**
  (`smart:favorites`, `smart:screenshots`, `smart:videos`, `smart:selfies`, `smart:live-photos`, `smart:portrait`, `smart:panoramas`,
  `smart:slo-mo`, `smart:time-lapse`, `smart:bursts`, `smart:raw`, `smart:animated`, `smart:long-exposure`, `smart:cinematic`), the
  same on every iPhone and after a reinstall, and PhotoKit's localized title as the name. **Decision:** not offered: Recents (that is
  *All photos and videos*), Recently Added, Hidden, Recently Deleted, Unable to Upload, **Shared Albums** (`albumCloudShared`: other
  people's, at reduced size, not part of the library) and My Photo Stream. An asset in several albums is one set of files whose
  `AlbumIds` (and sidecar) list them all; the selection takes it by any of them.
- **Resources → roles:** `.photo` (images) / `.video` (videos) = `original`, `.pairedVideo` = `live`, `.fullSizePhoto` /
  `.fullSizeVideo` = `edited`, `.fullSizePairedVideo` = `live-edited`, `.alternatePhoto` = `raw` (a second of a role: `raw-2`).
  Adjustment data, the adjustment bases, proxies and audio are not backed up. An asset with no unedited resource uses its first as
  the original. MIME types from the UTI (a table, then the extension).
- **Times:** `creationDate` → taken, `modificationDate` → modified (Unix ms, UTC; the tree's year and month in UTC as everywhere).
  **Each resource carries its own time in the tree** (`MediaResource.Modified`, new and optional in the client library): the
  original, the Live Photo's video and the RAW keep the creation time, the edit's render the asset's modification time. PhotoKit never
  changes an original, but it moves `modificationDate` with every favourite, album change or edit: with the asset's time on every
  file, each such change would read again (and, for iCloud-only originals, **download** again) every resource. Only the render and
  the sidecar are read again.
- Width and height in pixels, `duration` → `durationMs`, `location` → the sidecar's location (from the listing, no file read),
  `isFavorite`, `mediaSubtypes.photoScreenshot` → screenshot. Sizes PhotoKit does not tell are remembered from the last read
  (`ios-photo-sizes.json`, written a couple of seconds after the first new one), so an unchanged asset is not read again.

**Reading.** `PhotoReadStream` turns requestData's pushed pieces into a forward-only stream: at most 8 pieces wait in memory (the
handler blocks PhotoKit's queue while the backup is behind), so a large video is never held whole; an error arrives at the end of the
pieces, mapped by `IosPhotoMapping.ReadError`; disposing early cancels the request (`cancelDataRequest`).

**Authorisation** (`IosPhotoAccess`, PHAccessLevel.readWrite): `.authorized` = Full, `.limited` = Partial, denied, restricted and not
determined = None (the run stops with the reason and writes nothing, as on Android). Asked only by the Photos screen's *Allow* (the
same moment as Android, never at launch); once answered iOS does not ask again, so *Allow* then opens the app's page in Settings.
With limited access the screen and card say so in iOS's words (`IosPhotoTexts`) and offer *Choose photos…*
(`presentLimitedLibraryPicker`) beside *Allow full access…*. The location needs no permission of its own (no notice). The
`PHPhotoLibraryChangeObserver` is registered only once access is granted (registering earlier would make iOS ask at launch);
coming to the front and the observer raise `Changed` (a limited selection changed in the picker counts). Info.plist:
`NSPhotoLibraryUsageDescription` and `NSPhotoLibraryAddUsageDescription`; read/write access covers a restore's additions, so a restore
never asks again. `PHPhotoLibraryPreventAutomaticLimitedAccessAlert`: with limited access iOS otherwise asks "Select More Photos /
Keep Current Selection" when the app starts (seen in the simulator run); the app offers *Choose photos…* itself.

**iCloud originals** ("Optimize iPhone Storage"): requestData with `networkAccessAllowed` downloads them. **Decision: a local
setting, not part of the selection** — `IosPhotoSettings` (`ios-photos.json`, *Download originals from iCloud* on the Photos screen,
default on): it is about this iPhone's storage and data plan, the same for every Photos folder on it, and putting it into
`MediaSelectionDto` would change Contracts and the server for one platform. The folder's run conditions apply on top
(`SyncAgent.MediaOptions` → `MediaReadOptions.AllowNetwork`): a Wi-Fi-only folder on a metered network downloads nothing from iCloud,
also on *Back up now*. A resource that cannot come down now (network access not allowed: PHPhotosError 3164; iCloud unreachable,
interrupted: 3169, 3301, NSURLErrorDomain, CloudPhotoLibraryErrorDomain) is a `MediaUnavailableException` (an `IOException`): the
engine keeps the parent snapshot's version of the file as for any unreadable file, `MediaTree` records it (also when it is thrown part
way through the read) and **its sidecar waits with it** (sidecars are read after the files whose names sort before `.json`; a new
asset therefore never lands as a sidecar without its original, and an unchanged asset keeps its old sidecar), and `SyncAgent` leaves
these out of the run's errors: the run succeeds with "N left for the next run (why)". Nothing is ever taken for deleted. A video
original (`.mov` sorts after `.json`) of a new asset can land as its sidecar alone; the next run adds it, and a restore of such a
snapshot reports that one as missing its original.

**New photos.** While the app runs, `PHPhotoLibraryChangeObserver` → `PhotoChangeDebouncer` (5 quiet seconds, at most 60 after the
first change: a burst, an import or a restore's inserts are one run) → `AgentRuntime.Trigger` of every Photos folder (automatic: the
run conditions apply). In the background the Photos folders are in task 22's plan like every folder (`BackgroundPlanner.HasPlace`):
BGAppRefresh/BGProcessing runs them when due, and opening the app runs them. **Decision: no `PHPersistentChangeToken`.** It would
tell "nothing changed since the last backup" cheaply, but a due folder must still run (its success moves the reminder and the
server's overdue clock), and an unchanged library already costs only the listing and the sidecars (originals are not read); iOS 15
has no such token either.

**Restore** (`MediaRestorer` → `IosMediaLibrary.InsertAsync`): the restorer now hands over the sidecar's albums, location and the
further resources the library takes (`IMediaLibrary.RestoredRoles`: iOS takes `live` and `raw`, Android none), each opened from the
snapshot when written. Each resource is spooled to `tmp/async-restore` and moved into the library by one `PHAssetCreationRequest`
(`.photo`/`.video`, `.pairedVideo` for a Live Photo, which pairs again by the content identifier in both originals, `.alternatePhoto`
for RAW; `shouldMoveFile`), with the creation date (taken, else modified), location and favourite. PhotoKit refuses some resource
combinations without saying which in advance: a refused request is tried again without the RAW, then with the original alone
(`IosRestorePlan.Attempts`). Edits come back as the original (a render needs its adjustment data, which is not kept); the render
stays in the snapshot. **Albums** (`IosRestorePlan.Albums`): smart albums are never made (Favorites comes back as the flag, Videos or
Screenshots by what the asset is); a user album is found by its id (the same iPhone), else by its name, else made, once per name for
the whole restore. **Already there:** the same id and size, or (new ids after a reinstall or on another iPhone) an asset of the same
size with the same SHA-256 — any album, since iOS has the asset once (`relativePath` is empty, so the restorer's "same place" rule
does not narrow it); such an asset is put back into the sidecar's user albums it is missing from (`IMediaLibrary.AddToAlbumsAsync`,
new; nothing on Android). Full access is required as on Android. **Limit:** iOS gives albums new local identifiers on a new or wiped
iPhone, so a *Chosen albums* selection does not match there and its run refuses an empty snapshot: choose the albums again (or *All*).

**Not backed up / limits:** Hidden photos (PhotoKit lists them only with `includeHiddenAssets`; hidden means "not shown", and the
Hidden album is locked by Face ID on iOS 16+), Shared Albums, Recently Deleted, a burst's other photos (`includeAllBurstAssets`
false: what Photos shows), slow-motion timing and other edits as editable edits (adjustments are not kept, only the render);
Cinematic and spatial videos are kept as their original MOV with every track, and a restore gives that video back (whether iOS
lets it be re-edited as Cinematic again was not tried). Assets of an iCloud Shared Library are included like the person's own. The
`fileSize` key is not public API (it has been there since iOS 9; without it sizes come from the last read).

**Automation (tests only):** `photos…` commands (`PhotosAutomation`): the Photos screen (`photos-dialog`, `photos-allow`, `photos-more`,
`photos-albums`, `photos-cloud`, `photos-force` for the limited state's screenshot), the agent (`photos`, `photos-set`,
`photos-restore`, `photos-assets`) and the library as a person changes it in the Photos app (`photos-album-make`, `photos-album-add`,
`photos-album-remove`, `photos-favourite`; deleting a photo needs iOS's confirmation, which simctl cannot answer).

**Tests:** `ASync.Tests`: `MediaBackupTests` (a fake library, `Client/FakeMediaLibrary.cs`, linkable: the tree by year and month in UTC
with a sidecar each and byte-identical originals; the sidecar's fields, its stable bytes, unknown fields ignored, a newer format
refused; safe names, roles and the modified time without a date taken; the selection by album, date, videos and screenshots and the
counts; a second run reading no unchanged original but seeing a favourite in the sidecar, an edited photo read again; a copy in a
second album and a rename storing almost nothing; a deleted photo kept in the older snapshot; no permission stopping the run with
the reason and nothing written, partial access backing up what it sees, an emptied selection refused without an empty snapshot; the tree read-only; restoring a wiped library, skipping by id
and then by content, the relative path, album, favourite and date taken, a different photo of the same size not skipped, a copy in
another album not counting), `DeviceListServiceTests` (an asleep phone woken and asked and its list kept; not woken or a refused wake
→ the last list; a slow, failing or refusing answer, someone else), `ApiPhotosTests` (PostgreSQL: the selection
instead of a path, a computer refused, no albums refused, a selection kept by an edit without one, the phone's own change and report
counts, a phone creating and joining Photos folders with a selection; albums offline and never reported, reported by the phone, live
over a real hub client with partial access explained, browsing turned off → the last list; owner only, people and devices apart, a
computer's "no photo library"), `ApiSecurityTests` (the new endpoints classified); since task 23 also an iOS-shaped snapshot (source, Live Photo video
handed to the restore, albums put back) and a file the library cannot give now (left for the next run, kept, no error).
`ASync.App.Tests`: `IosPhotosTests` (task 23: roles, ids, times in UTC, MIME, smart and user albums and their counts, an asset in
several albums once, the authorisation, read errors, the backup's files and `ios-photokit` sidecars, a favourite reading no original,
remembered sizes, iCloud-only originals waiting and never deleted, streamed reads and early cancels, restore plans, Live Photo pairs,
refused resource sets, albums made once, skipped assets put back into albums, the observer's debounce, Photos folders in the BGTask
plan, the setting, the texts), `PhotosTests` (the card, the
explanation and the system's question, the restore's snapshot choice, albums chosen and sent with a vanished album kept, everything, partial access and Back, the
restore's progress, New folder and Add to a folder on a phone and not on a computer, the views at 360 px; the iPhone's form: limited
access with *Choose photos…*, the iCloud switch, iOS's words). `scripts/smoke-android.sh` (its photos part is
`scripts/smoke-android-photos.sh`) and `scripts/smoke-ios.sh` (its photos part is `scripts/smoke-ios-photos.sh`): see their headers
and "Milestones".

### Contacts and calendars (task 20)

Asked for: "back up the phone's contacts and calendars, choosing what from the web the same way photos choose albums; restore is an
import". Agreed with the person: the model fits iOS (Contacts framework, EventKit) without server or format changes, so the platform part
is behind interfaces with fakes for tests. Code: `ASync.Contracts/Collections.cs`, `ASync.Client.Core/Collections/` (`Contacts.cs`,
`Calendars.cs`: the platform-neutral models and `IContactsSource` / `ICalendarSource`; `VCard.cs`, `ICalendar.cs`: the writers and
readers; `CollectionLayout.cs`; `CollectionTree.cs`; `CollectionRestorer.cs`), the Android head's `AndroidCollections.cs`,
`ASync.Api/Services/DeviceListService.cs`, `Controllers/DeviceListsController.cs`, `SnapshotService.cs`'s `CollectionMerge`, the
web UI's `components/SelectionFields.tsx`, the app's `SelectionViewModel` / `Views/SelectionView.axaml`.

**Model** (migration `ContactsCalendarsCollections`; see "Data model"):
- Two folder kinds, **Contacts** and **Calendars**, Backup only (like Photos: any encryption, retention, prune, check, recovery
  key; several phones can share one; in the open layout they share its tree and snapshots, see "Open layout"). Phones only (`FolderService.HasPhotoLibrary`: Android, iOS); a
  computer gets "Only phones back up their contacts / calendars…" (400).
- Per device a **`CollectionSelectionDto`**: `all`, or `collections` = stable ids with the names they had when chosen (contacts: accounts;
  calendars: calendars), and for calendars `pastDays` ("events since": 730 = the last two years by default, null = everything; a
  rolling window, counted back from each run). `AttachDeviceRequest`, `UpdateDeviceFolderRequest`, `DeviceCreateFolderRequest`,
  `DeviceJoinFolderRequest` carry it as `Collections` (null keeps the saved one, everything for a new membership); `FolderDeviceDto` and
  `DeviceFolderDto` show it. `FolderService.ApplyPlace` validates (at least one when not `all`, at most 500, ids up to 300 characters,
  `pastDays` 1–36500) and stores the local path empty.
- **Decision: the selection reuses task 19's column** `FolderDevice.MediaSelectionJson` (jsonb): the folder's kind says which shape it
  holds (`MediaSelectionDto` for Photos, `CollectionSelectionDto` for Contacts and Calendars; `FolderService.Media` / `Collections` read
  it only for their kinds). It generalises cleanly (one membership has one kind), so no new column. The **counts** reuse
  `MediaPhotos` / `MediaVideos` / `MediaBytes` the same way: contacts or events, accounts or calendars, bytes, from
  `SyncReportRequest.Collections` (`CollectionCountsDto`), shown as `FolderDeviceDto.CollectionCounts`.
- **New column, really needed:** the last lists a device reported, for both kinds at once (a phone has both, and a photo album list
  too): `Device.CollectionListsJson` (jsonb, keyed by kind: `{collections, access, items, at}`; at most 1000 entries each; names and
  counts only).

**Lists for the web UI** (`GET /api/devices/{id}/collections?kind=Contacts|Calendars` → `DeviceCollectionsDto {live, collections, access,
reportedAt, message, items}`; people only, owner only (404), rate-limited like browsing): exactly the albums' mechanism (task 19) — the
SignalR client result `collections` (`CollectionsRequest {kind}` → `CollectionsReply`) on the device's newest connection, an asleep phone
woken with the `browse` push first, the same "Allow browsing folders from the web" switch, and the stored list with `live: false` and the
reason when it cannot be asked (offline, not woken, turned off, an older app, no answer). `DeviceBrowseState.Contacts` /
`.Calendars` (`MediaAccess`; null from older apps) say whether to ask. Devices report their lists after every backup of the kind
(`PUT /api/sync/collections`, device only). A `CollectionDto` is `{id, name, count, account, color, readOnly}`: for an account,
`account` is its type for people ("Google", "Phone", "SIM", "WhatsApp"); for a calendar, the account it belongs to and its colour.

**What is stored — the permanent format** (`CollectionLayout`, `VCard`, `ICalendar`, `CollectionInfoFile`; **part of the repository
format**: change only with a new `format` in the JSON files and a reader for the old one):

```
Contacts:   <account name>~<8 hex of SHA-256(account id)>/account.json
            <account name>~<…>/<display name>~<contact short id>.vcf       one vCard 4.0 per contact, its photo embedded
Calendars:  <calendar name>~<calendar short id>/calendar.json
            <calendar name>~<…>/<title>~<event short id>.ics              one VCALENDAR per event, its exceptions inside
```

- Names are made safe like a Photos snapshot's (`MediaLayout.Safe`, at most 80 characters; `account`, `calendar`, `contact`, `event`
  when nothing is left); the short id after the last `~` keeps two "John Smith" or two "Lunch" apart, and a renamed contact or event
  keeps its id in its name (a new path, the same chunks: nothing uploaded but the changed card). Android: an account's id is
  `<account type>:<account name>` (`local` for contacts in no account, the phone's own), a contact's short id its raw contact `_id`, a
  calendar's and an event's their `_id`.
- **account.json / calendar.json, format 1** (UTF-8 JSON, indented, fixed field order): `format, source, kind ("contacts" |
  "calendar"), id, name`, then for accounts `type, typeLabel`, for calendars `account, accountType, color (#rrggbb, when known),
  timeZone (when known)`, then `readOnly`. Readers ignore fields they do not know and refuse a higher format.
- **vCard 4.0 (RFC 6350), one card per file.** Properties in this fixed order: `BEGIN, VERSION:4.0, PRODID:-//ASync//Contacts 1//EN,
  UID` (the source's stable id: Android `android:raw:<_id>`), `FN` (the display name, else one made of the parts, else a phone or email,
  else "Unnamed"), `N` (family;given;middle;prefix;suffix — always written), `X-PHONETIC-LAST-NAME / -FIRST-NAME / -MIDDLE-NAME`,
  `NICKNAME`s, `BDAY` / `ANNIVERSARY` (basic ISO form, `19850415`, `--0601` without a year), other dates as `itemN.X-ABDATE` with
  `itemN.X-ABLABEL`, `TEL`s, `EMAIL`s, `ADR`s (pobox;neighbourhood;street;city;region;code;country, the formatted address as `LABEL`),
  `ORG` (company;department) with `TITLE` (grouped `itemN.` when there are several), `URL`s, `IMPP`s (`<scheme>:<handle>`: `skype:`,
  `xmpp:`, …; SIP addresses as `IMPP:sip:…`), `RELATED;VALUE=text`, `NOTE`, `CATEGORIES` (the contact's groups by title, not the
  system groups), `X-ASYNC-STARRED:TRUE`, `X-ASYNC-SOURCE-ID` (the sync server's id), `PHOTO:data:image/<type>;base64,…` (the largest
  photo the phone has: Android's display photo, else the thumbnail), `END`. Types are vCard `TYPE` values (`cell`, `work,fax`,
  `home`, …), `PREF=1` for the primary one, and labels the phone has but vCard has no type for ("Dacha", Android's "Car") follow the
  Apple convention every major address book reads: `item1.TEL:…` + `item1.X-ABLABEL:Dacha`. Text is escaped (`\\ \, \; \n`), lines
  end in CRLF and fold at 75 octets without splitting a UTF-8 sequence. **No `REV`** or other "made at" stamp.
- **iCalendar (RFC 5545), one VCALENDAR per event:** `VERSION:2.0, PRODID:-//ASync//Calendars 1//EN, CALSCALE:GREGORIAN`, a
  `VTIMEZONE` per zone used (sorted by id; generated from the system's zone data for the year of the event's first start: each
  transition that year as `STANDARD` / `DAYLIGHT` with `TZOFFSETFROM/TO`, and a yearly `RRULE` (nth or last weekday of the month) when
  the next year has the same one; no `TZNAME`, which depends on the system's language), then the event's `VEVENT`, then each exception's
  `VEVENT` in the order of the occurrences they replace. A VEVENT: `UID` (the event's UID where it has one — Android's `UID_2445`, set by
  invitations and by ASync's restores — else its id, `android:event:<_id>`), `DTSTAMP` (required by RFC 5545: the last modification
  where the provider knows it, else the creation, else the start — Android keeps neither, so the start: deterministic), `CREATED`,
  `LAST-MODIFIED`, `RECURRENCE-ID` (exceptions: the original occurrence, in the series' zone, or a DATE for all-day series), `DTSTART`,
  `DTEND` or (recurring) `DURATION` (normalised: Android's `P900S` becomes `PT15M`), `SUMMARY`, `LOCATION`, `DESCRIPTION`, `RRULE`,
  `EXRULE`, `RDATE`, `EXDATE` (as the provider stores them; Android's `<tzid>;` prefix becomes `TZID=`), `STATUS` (a cancelled
  occurrence is an exception with `STATUS:CANCELLED`), `TRANSP`, `CLASS`, `ORGANIZER`, `ATTENDEE`s (`CN`, `CUTYPE`, `ROLE`,
  `PARTSTAT`, as stored), `X-ASYNC-COLOR` (the event's own colour), `VALARM`s (`ACTION:DISPLAY`, `DESCRIPTION` = the title,
  `TRIGGER:-PT10M`, and `X-ASYNC-METHOD:email|sms|alarm` for Android's other reminder methods). Times: a timed event in a zone in
  local time with `TZID` (a weekly 10:00 stays 10:00 across daylight saving); all-day events as `VALUE=DATE` (Android keeps them at UTC
  midnight); times without a known zone in UTC (`…Z`).
- **Deterministic:** an unchanged contact or event gives identical bytes (tested), so it is stored once.
- `VCard.Parse` and `ICalendar.Parse` read what the writers write, and the usual vCard 3/4 and iCalendar of other programs well enough to
  import (vCard 3 `ENCODING=b` photos, `TYPE=CELL,VOICE`, several cards or VCALENDARs per file, VEVENTs with RECURRENCE-ID attached to
  their series by UID).

**Running** (`CollectionTree`, `SyncAgent.RunFolderAsync`): the normal `BackupJob` with a read-only tree over the source and the
membership's selection (like `MediaTree`), listed once when first used.
- **Incremental where the provider gives a version:** Android's raw contacts have `VERSION` (the provider bumps it on any change, its
  photo included). A contact whose version is unchanged is listed with the size it had (`GeneratedSizeCache`, `contacts-sizes.json` in
  the folder's state directory) and its contact's `CONTACT_LAST_UPDATED_TIMESTAMP`, so `BackupRunner` takes it from the parent snapshot
  **without generating it or reading its photo**; a new or changed one is generated while listing (to know its size) and kept in memory
  until read (up to 48 MB, generated again beyond). Losing the cache costs one full read. **Events have no version on Android** (no
  modification time either): every event is generated while listing and always read (`ILocalTree.AlwaysRead`), and an unchanged one
  dedups to the stored blob (cheap: provider queries, no files).
- The message has the counts ("Snapshot 1a2b3c4d: 312 contacts in 2 accounts (4.1 MB), …"; "1840 events in 3 calendars"), the report
  carries them, and the lists are reported afterwards.
- **No empty snapshot over a good one** (`BackupJob`): a selection that shows no contacts / events while this device has an earlier
  snapshot (the account removed, the calendar wiped) fails with "No snapshot was made: the last one keeps them".
- **Background (Android):** `BackgroundPlanner.HasPlace` takes both kinds (their periodic jobs with the run conditions);
  `CollectionTriggerWorker` (`contacts-trigger`, `calendars-trigger`) is a one-time WorkManager job with a content-URI trigger on
  `ContactsContract.AUTHORITY_URI` / `CalendarContract.CONTENT_URI` (descendants), a 10-second update delay (an edit, or a sync bringing
  many, is one run), at most 2 minutes, and the network; it runs every unpaused folder of its kind as an automatic run (run conditions
  apply) and appends the next trigger (`BackgroundWork.EnsureCollectionTriggers`: while there are such folders and ASync may read them).

**Android** (`AndroidContactsSource`, `AndroidCalendarSource`, `AndroidCollectionAccess`):
- Contacts are **raw contacts** (one account's record, not the merged contact the Contacts app shows), so every account backs up and
  restores on its own. Accounts are the `(account_type, account_name)` pairs of the raw contacts, plus the Google accounts of the phone
  (they take a restore while they hold none) and the phone itself (`local`, "Phone"); messaging apps' accounts (WhatsApp, Telegram,
  Viber, Skype, …) are read-only (backed up, not restored into). Data rows map both ways: name (and phonetic), nickname, phone (Android's
  20 types to vCard types, or a label), email, postal address, organisation, IM (protocol → scheme), website, event, relation, SIP,
  note, group membership (titles of non-system groups), photo (`DisplayPhoto` by `PHOTO_FILE_ID`, else the row's thumbnail).
- Calendars: `Calendars` rows (read-only below `CAL_ACCESS_CONTRIBUTOR`: holidays, contacts' birthdays, read-only shares), `Events`
  (`deleted = 0`; exceptions are the rows with `ORIGINAL_ID`; "events since" through `LAST_DATE`, null for a never-ending series),
  `Reminders` and `Attendees`.
- **Permissions:** READ_CONTACTS / READ_CALENDAR, explained in the app first (the Contacts or Calendars screen); WRITE_CONTACTS /
  WRITE_CALENDAR asked **only when a restore starts** (and the restore waits for the answer, a minute at most). Request codes 4/5 and
  6/7; answers and coming back to the front raise `Changed`.

**Restore** (`CollectionRestorer`, control op `restore-collections {folderId, snapshot?, target?}`, the card's *Restore into the
contacts… / calendars…*: first the snapshot (as for photos, `collection-snapshots`) and where to — *The accounts / calendars they came
from* (`target` null) or one of the phone's writable accounts / calendars): each directory of the snapshot is imported into the target,
or into the account or calendar its JSON names when the phone still has it, else the one writable account of the same name and type (a
calendar: of the same name and account; task 24, for iOS's new identifiers on another iPhone) — otherwise that directory is reported,
not guessed. An
entry already there is skipped — a contact with the same id and name, or the same name, phone numbers and email addresses; an event with
the same UID (or id) and title, or the same title, start, length and rule — and **nothing on the phone is changed or deleted**: a restore
only inserts (Android: a raw contact with its data rows in one batch, the photo as the photo row's blob; an event with its reminders and
attendees, then its exceptions through `Events.CONTENT_EXCEPTION_URI`; the UID goes into `UID_2445`, so a second restore skips by UID).
Not restored: group memberships (the CATEGORIES stay in the file), the starred flag of other accounts' sync adapters, event colours. The
agent runs it; `AgentStatusDto.CollectionRestore` (a `MediaRestoreDto`) is shown on the card with a bar.
- `async-cli restore` writes the tree as it is: plain `.vcf` / `.ics` files any address book or calendar imports, plus the JSON. The
  web snapshot browser lists and downloads them, and **downloads an account as one .vcf, a calendar as one .ics** (done:
  a download link with `merge: true`; `CollectionMerge`: the
  cards one after the other, or one VCALENDAR with each zone once, every VEVENT, and `X-WR-CALNAME` from calendar.json).

**App** (`SelectionViewModel.ForCollections`, the same dialog as Photos'): first, while ASync may not read them, why it asks and what it reads
(never changed or deleted, only to the own server's storage; adding asked only for a restore), *Allow access to contacts / calendars*
and *Open the app's settings*; then *All contacts* / *All calendars* or *Chosen accounts* / *Chosen calendars* (the phone's own list,
`collection-list`, with counts, the account and the calendar's colour; chosen ones the phone no longer lists are kept), and for calendars
*Events since* (the last year, 2 years, 5 years, everything). The card shows the selection, the last backup's counts and bytes, an access
notice and pill, *Back up now*, *Contacts… / Calendars…* and *Restore into the contacts… / calendars…*. *New folder* on a phone offers
*Contacts* and *Calendars* (named and rooted `contacts` / `calendars` unless typed otherwise); *Add to a folder* offers the owner's
Contacts and Calendars folders on a phone only. Control ops (protocol 1): `collection-list {kind}`, `set-collections {folderId,
collections}`, `collection-snapshots`, `restore-collections`, and `join-folder` with `collections` instead of `path`.

**Web UI:** the folder form's type picker has *Contacts* and *Calendars*; the device form of such a folder lists phones only and shows
`SelectionFields` instead of the path (Chosen …: a summary line and *Choose albums/accounts/calendars…*, which opens the list as a
picker dialog on a draft, at once when nothing is chosen yet; live pill or "Reported 2 h ago", Refresh, chosen ones no longer listed kept and
marked, read-only calendars marked, *Events since*); the Folders page shows what each phone backs up and the last backup's counts; the
snapshot browser's account / calendar directories have *One .vcf* / *One .ics*.

**Tests:** `ASync.Tests`: `CollectionBackupTests` (fakes in `Client/FakeCollections.cs`: a vCard written exactly as the format says —
Unicode, escaping, folding at 75 octets, custom labels, photo — and read back to the same contact; vCard 3 of other programs; the
contacts tree by account with account.json byte for byte; a second run generating no unchanged contact (no photo read) and seeing a
changed one; without the size cache the same bytes; a deleted contact in the older snapshot; no permission stopping the run with the
reason; an emptied account refused without an empty snapshot; the tree read-only with its counts; restoring into a wiped account,
then skipping, by id on the same phone and by content into another account, an account the phone no longer has reported; a recurring
event with its zone (VTIMEZONE with the EU rules for Europe/Kyiv), rule, exceptions (moved and cancelled), attendees and alarms written
line for line, deterministic, and read back; all-day events as dates and UTC events without a zone; the calendars tree with
calendar.json, "events since" leaving old events out but keeping a never-ending series; unchanged events stored once and a same-size
title change seen; restoring a wiped calendar with the exceptions and the UID, skipping, into another calendar; read-only calendars
not restored into; the selection's rules and descriptions), `ApiCollectionsTests` (PostgreSQL: the selection instead of a path, phones
only, Mirror refused, none chosen refused, contacts without "since", calendars with the default two years and with everything, kept by
an edit, the phone's own change and report counts; a phone creating and joining them; lists offline, reported per kind, live over a
real hub client for both kinds, an older app and browsing turned off → the last list; owner only, people and devices apart, a wrong
kind, a computer). `ASync.App.Tests`: `CollectionsTests` (the cards, the explanation and the read-only question, choosing calendars and
"since" with a vanished one kept, the restore's snapshot and target with WRITE asked only then and its progress, a refused WRITE not
starting it, New folder and Add to a folder on a phone and not on a computer, the views at 360 px). `scripts/smoke-android.sh` (its
contacts and calendars part is `scripts/smoke-android-collections.sh`): see its header and "Milestones".

#### iOS contacts and calendars (task 24)

The iPhone backs up its contacts and calendars exactly as Android does, with the same server, Contracts, selection, layout,
`VCard` / `ICalendar` writers, `CollectionTree`, `CollectionRestorer`, hub list request and app screens; the JSON's `source` is
`ios-contacts` / `ios-eventkit`, as the format anticipated. Code: `src/ASync.App.iOS/Collections.cs` (the frameworks: `ContactsBridge`,
`EventKitBridge`, `IosCollectionAccess`, `IosCollections`), `Shared/IosContacts.cs` (`ICNContacts`, `IosContactMapping`,
`ContactVersionStore`, `IosContactsSource`), `Shared/IosCalendars.cs` (`IEventKit`, `IosEventMapping`, `IosCalendarSource`),
`Shared/IosRecurrence.cs` (EventKit rules ↔ RRULE, their occurrences), `Shared/IosCollectionTexts.cs` (all linked into ASync.App.Tests),
`CollectionsAutomation.cs` (tests only). As for photos, the frameworks sit behind thin interfaces without decisions; every mapping is
tested on Linux against `FakeContacts` / `FakeEventKit`.

**Contacts** (`IosContactsSource` over `ICNContacts`):
- **Accounts are `CNContainer`s** (`identifier` → id, `HashId` → short id): local → "iPhone", Exchange → "Exchange", CardDAV →
  "CardDAV", and **iCloud**, which the framework only calls CardDAV: a CardDAV container named "iCloud" (or "Card", as some iOS
  versions name it) is shown and stored as "iCloud". `type` in account.json: `local`, `exchange`, `carddav`. None is read-only.
- **Contacts are `CNContact`s fetched per container with `unifyResults = false`**: each container's own record, not the unified card
  the Contacts app shows (as Android's raw contacts). `identifier` is the id and the UID; the short id is it with `:` / `/` → `_`.
  Fields: the name parts and phonetic names, nickname, organisation / department / job title, phones, emails, URLs, postal addresses,
  birthday (`NSDateComponents`, year optional) and dates, relations, instant messaging (service → IMPP scheme: Jabber/GoogleTalk →
  `xmpp`, Skype → `skype`, …), **social profiles** as `IMPP:x-social-<service>:<user>` (vCard 4 has no property; a profile with only a
  URL becomes a labelled URL), the photo (`imageData`, else the thumbnail), the groups (`CNGroup`s with members) as CATEGORIES, the
  display name from `CNContactFormatter` (the person's name order).
- **Labels** (`IosContactMapping.FromLabel` / `ToLabel`): the framework's own labels are `_$!<Name>!$_` (plain `iPhone`, `iCloud` and
  `Apple Watch`, as the constants read on the iOS 26 simulator show):
  Mobile → `cell`, Home → `home`, Work → `work`, HomeFAX → `home,fax`, WorkFAX → `work,fax`, OtherFAX → `fax`, Pager → `pager`, Other →
  no type; iPhone → `cell` + X-ABLABEL `iPhone`, Apple Watch, Main, School, Homepage, iCloud and system relation names other than
  parent/child/friend/spouse → X-ABLABEL; custom labels as they are. Back: the system label a type and label came from, a label with a
  system name (Android's "Main", "Father") as iOS's own, the closest type otherwise (anything with `cell` → Mobile, `fax` → the right
  FAX). The raw constants are checked on the simulator (`pim-labels`).
- **Not backed up: notes.** `CNContactNoteKey` needs Apple's `com.apple.developer.contacts.notes` entitlement (granted on request to
  App Store apps); fetching it without throws, so it is never fetched and a restore adds no notes. Not restored either: the starred
  flag (iOS keeps favourites elsewhere), non-Gregorian birthdays, previous family name.
- **Decision: a version derived from the content, not `CNChangeHistoryFetchRequest`.** iOS keeps no per-contact version or modification
  time. The change-history API is reachable from .NET, but a token only says what changed since the token; a backup still needs, per
  contact, something to compare with the parent snapshot (also for a new folder, a lost token or a history iOS truncated), and the
  token's persistence across restores, account changes and resets would be a second state to keep right. Instead the listing reads
  every contact with every key but the full image (the thumbnail instead) and `IosContactMapping.Version` hashes the card without
  the photo plus the thumbnail (iOS renders a new thumbnail whenever the photo or its crop changes). `ContactVersionStore`
  (`ios-contact-versions.json` in the store) remembers when each contact got its version and gives that as its time in the tree, so a
  changed contact has a new time and size together and an unchanged one keeps both: `BackupRunner` takes it from the parent snapshot
  without generating it or reading its photo. Losing the file costs one full read.
- **Access:** `CNAuthorizationStatus` authorized = Full, iOS 18's **limited** = Partial (only the shared contacts are listed and
  backed up; the screen and card say so in iOS's words). The limited-access picker (`ContactAccessPicker`) is SwiftUI-only and not
  reachable from .NET: the text points to Settings › Apps › ASync › Contacts. One permission covers adding: with limited access a
  restore's new contacts join the shared ones.

**Calendars** (`IosCalendarSource` over `IEventKit`):
- **Calendars are event `EKCalendar`s**: `calendarIdentifier` → id (`HashId` short id), `EKSource` → the account (local → "iPhone";
  a CalDAV source named iCloud → "iCloud"; Exchange, CalDAV, Subscribed), `CGColor` → `#rrggbb`, `allowsContentModifications` false →
  read-only (subscribed and holiday calendars: backed up, not restored into). **Decision: the Birthdays calendar is not offered**: iOS
  makes it from the contacts' birthdays (the Contacts folder keeps them) and nothing can be restored into it.
- **Events come from occurrences.** EventKit has no "list the series" call: `eventsMatchingPredicate` lists occurrences (at most four
  years per predicate; the source asks in pieces of three, from "events since" — everything: from 1970 — to **five years ahead**, the
  horizon a never-ending series needs) and drops the deleted ones without saying so. `IosEventMapping.Events` builds the series back:
  occurrences grouped by `eventIdentifier`; **a detached occurrence listed under an identifier of its own** — on the iPhone's own
  calendars (iOS 26 simulator, task 24's first CI run) it even has a `calendarItemExternalIdentifier` of its own — joins the series
  with its UID in the same calendar, else the one series whose rule has its original date (`occurrenceDate`, which differs from its
  start; `isDetached` is not relied on) and lists no occurrence then; a single event as it is; a series as its master — the start of its first
  occurrence (`eventWithIdentifier`), the length as DURATION, the rule as RRULE — with its **detached occurrences as exceptions**
  (RECURRENCE-ID = `occurrenceDate`; a cancelled one keeps STATUS:CANCELLED) and **deleted occurrences as EXDATE**: the rule's
  occurrences (`IosRecurrence.Occurrences`, wall time in the event's zone) that EventKit no longer lists, inferred only more than a week
  inside the window (a moved occurrence near its edge could otherwise look deleted) and only when every listed occurrence is one the
  rule has (otherwise the rule is computed differently from EventKit and nothing is inferred, logged), not for BYWEEKNO/BYYEARDAY rules
  or several rules. A series edited "for future events" is two series in EventKit (the old one ends with UNTIL) and two files here.
- Fields: UID = `calendarItemExternalIdentifier` (eventIdentifier changes with syncs, so the UID is the key; the file's short id is
  16 hex of SHA-256 over the calendar and the UID), title, location, notes → DESCRIPTION, `timeZone` (floating timed events get the
  device's zone), all-day events as DATE values (EventKit's local midnight to the last second of the last day → the model's UTC
  midnights), status, availability → TRANSP, organizer and **attendees** (`EKParticipant` role / status / type → ROLE / PARTSTAT /
  CUTYPE), alarms (relative offsets; absolute ones as minutes before the start), `lastModifiedDate` → LAST-MODIFIED and the file's
  time (a series: its newest occurrence change). Not kept: an event's URL and structured location (no field in the model),
  reminders (`EKReminder`: out of scope, they are not calendars).
- **Decision: events are generated and read on every run** (`AlwaysRead`, as on Android), not skipped by `lastModifiedDate`: the
  listing has every event whole anyway (no per-event read to save), an unchanged event gives the same bytes and deduplicates, and a
  version from the modification time would miss changes that do not move it (an occurrence deleted from a series, the window sliding
  past an old exception). The time is still each event's real modification time.
- **Access:** EventKit's full access only (`EKAuthorizationStatus` 3: iOS 17's *Full Access*, earlier *Authorized*); *Add Events Only*
  (4) reads nothing, so it counts as no access (the explanation says to choose *Allow Full Access*). iOS 17+ asks with
  `requestFullAccessToEvents` (`NSCalendarsFullAccessUsageDescription`), iOS 15/16 with `requestAccess` (`NSCalendarsUsageDescription`).

**Permissions, asked at the same moments as Android:** only the Contacts or Calendars screen's *Allow* asks (never at launch); iOS
asks once, so afterwards *Allow* opens the app's page in Settings. iOS has no separate write permission: a restore needs no second
question (`RequestWrite` = `RequestRead`), and the shared restore flow's "ask for WRITE" step passes at once. The screens show the
platform's words (`ICollectionAccess.Note` and `PartialText`, new and optional: null on Android): which answer to choose, that notes
stay on the iPhone, that guests cannot be put back, what limited access means. Info.plist: `NSContactsUsageDescription`,
`NSCalendarsFullAccessUsageDescription`, `NSCalendarsUsageDescription`.

**Change triggers:** `CNContactStoreDidChange` and `EKEventStoreChanged` (registered once access is granted; registering never asks)
→ `PhotoChangeDebouncer` (5 quiet seconds, at most 60) → `AgentRuntime.Trigger` of every folder of that kind (automatic runs: their
conditions apply). A restore's own additions trip them once more; that run finds the new entries unchanged. In the background the
Contacts and Calendars folders are in task 22's BGTaskScheduler plan like every folder (`BackgroundPlanner.HasPlace`).

**Restore** (`CollectionRestorer`): contacts through `CNSaveRequest.addContact(toContainerWithIdentifier:)`, then their groups by
title (found in the container or made once; Exchange containers have no groups, their CATEGORIES stay in the file); events through
`EKEventStore.save` with the rule (one RRULE: iOS stores no second rule, no RDATE or EXRULE — such an event is added and the rest
reported) and alarms, then each EXDATE and cancelled exception removes that occurrence and each changed exception changes it
(`span: thisEvent`). **Attendees and the organizer cannot be written by EventKit** (no API): they stay in the file. All-day events go
in as EventKit keeps them (local midnight to the last second of the last day), timed events in their zone (UTC when they have
none). Skipping what is there works as on Android, by content where ids differ: `ICalendar.ContentKey` now compares the rule in a
normal form (`NormalizeRule`: parts sorted, INTERVAL=1, WKST and UNTIL's time left out), since EventKit gives a series back in its own
words. **New in the restorer for both platforms:** when the account or calendar a directory names is not on the phone, the one
writable account of the same name and type (or calendar of the same name and account) takes it — iOS gives containers and
calendars new identifiers on another iPhone or after a reset, while "iCloud" stays "iCloud"; with none or several, the directory is
reported as before.

**Automation (tests only):** `pim…` commands (`CollectionsAutomation`): the screens (`pim-dialog`, `pim-state`, `pim-allow`, `pim-ask`,
`pim-choose`, `pim-save`, `pim-force`, `pim-restore-choose|confirm|cancel`), the agent (`pim contacts|calendars`, `pim-set`,
`pim-restore`), and the address book and calendars as another app changes them, through the frameworks (`pim-seed`, `pim-edit`,
`pim-wipe`, `pim-dump`, `pim-labels`).

**Tests:** `ASync.App.Tests`: `IosCollectionsTests` (labels both ways and every system label round trip, containers and iCloud,
access, every contact field and groups, the card's lines with `ios-contacts`, unchanged contacts not read again and a changed or
re-photographed one seen, the versions across processes, restores into the wiped container with the group made once and nothing
duplicated, iCloud found by name on another iPhone or the account reported; rules ↔ RRULE, refused rules, occurrences at the same
local time across DST, monthly and yearly forms, COUNT and UNTIL; ContentKey's normal form; a series with a moved and a deleted
occurrence written line for line, all-day events and series, attendees and alarms, a split series, a detached occurrence under its own
id, a rule computed differently inferring nothing; calendars and Birthdays, write-only access, the window and EventKit's pieces; the
calendar tree with `ios-eventkit` and unchanged events stored once; restores with the series' changes, into a calendar of the same
name or a chosen one, read-only refused, RDATE reported; the change triggers' plan and debounce; the texts). `scripts/smoke-ios.sh`
(its contacts and calendars part is `scripts/smoke-ios-collections.sh`): see its header and "Milestones".

## Packaging and CI

- **Build once, reuse, publish** (`.github/workflows/docker-publish.yml`, "Build, test and release"). Macs and Windows
  runners are few and slow, so nothing is built or tested twice for the same sources, and a release builds nothing.
  - **Parts and hashes.** `.github/scripts/ci-parts.mjs` lists the parts (`test`, `e2e`, `compat`, `desktop-win`, `desktop-osx`,
    the five desktop targets, `android`, `emulator`, `ios-sim`, `ios`, `images`) and the files each is made from. A part's hash covers git's blob ids of
    those files, its definition, the text of its job in the workflow, and `VERSION` where it is baked in (packages, APK,
    images). A delta update also depends on the release it starts from. It is a hash of contents, not the commit: a merge, a
    rebase or a docs change keeps it. **A file no part names counts for every part** (unless it is in `IGNORED`): when it
    cannot be told what a change affects, everything runs. A new project or script has to be listed there.
  - **Proofs and packages** are artifacts, which every branch can find (caches cannot be shared between branches):
    `ok-<part>-<hash>` says the job passed, `pkg-<part>-<version>-<hash>` holds packages, built only after the tests of the
    same commit passed. Only artifacts of the repository's own runs count, never a fork's. Packages are kept 30 days.
  - **`plan`** (the first job) looks them up and turns the other jobs on or off; its table (part, hash, why) is in the run's
    summary. `node .github/scripts/ci-parts.mjs show` prints the hashes of a local commit. Skipped jobs would skip everything
    after them, so each later job's `if` says itself that nothing before it may have failed or been cancelled.
  - **Branches `ci/<task>`** (`scripts/ci.sh <task>`: pushes the commit, waits, prints the failures) run what a change affects
    and keep its packages. `ci/<task>-only-<parts>` (`test`, `e2e`, `desktop`, `packages`, `apk`, `android`, `ios`, joined with "-") runs
    just those and leaves no proof, for a quick try. `--done` deletes the branches after the merge.
  - **`main`** normally finds everything done by the branch and only builds the Docker layers for the cache.
  - **A version tag** downloads the packages of its sources from the runs that built them, builds what is missing or expired,
    pushes the Docker images, then publishes the GitHub Release and sends the iPhone app to TestFlight. The release notes in the Velopack feed are written then:
    the packages may be older than the last words in `RELEASE_NOTES.md`.
  - **`compat`**: `scripts/e2e-sync.sh` with the last release's own `async-cli` (`ASYNC_E2E_RELEASED_CLI`) against this server. `e2e`
    builds both sides from one commit and cannot see a server change that breaks installed clients.
  - **`cleanup`** (after a successful push to a branch) deletes the artifacts whose sources neither `main`, a `ci/` branch nor the newest tag has any more (an earlier
    build of the same version above all), and logs older than a week. On a branch that defines the parts
    differently than `main` it only lists them: it could not tell what `main` is made of.
- **Docker** `async-server` and `async-cli` (`Dockerfile.cli`): built for linux/amd64 and arm64
  (`.github/workflows/docker-publish.yml`).
  - **Publishing is triggered by pushing a version tag:** `git tag v<VERSION> && git push origin v<VERSION>`.
    The tag must equal `v` + the `VERSION` file, or the build fails. The same tag makes the GitHub Release with
    the desktop, CLI and Android packages (below), published as soon as every part has passed or was passed before.
  - Image tags are `latest`, the `VERSION` value and `sha-…`.
  - **Docker Hub descriptions** (tags only): each image's description is the README adapted for Docker Hub by
    `.github/scripts/dockerhub-readme.mjs` (the same converter as the owner's other repositories, plus `--sections` and
    `--title`): the README's introduction and the sections about that image (`async-server`: Run it, Alerts, Quotas and
    storage health, Known limits, License; `async-cli`: Run an agent, License; the matrix's `readme-sections`), the other
    sections as links to GitHub, relative links and images pointing to GitHub, a link to the repository, at most 25,000
    bytes; plus a short description, through `peter-evans/dockerhub-description`. `DOCKERHUB_TOKEN` needs the "Read, Write,
    Delete" scope for it (a "Read & Write" token pushes images but cannot edit descriptions). Renaming one of those README
    sections fails the step until the matrix names it again.
  - Only tags publish. A manual run (`workflow_dispatch`) pushes the images of the chosen ref under `sha-…` only, so it cannot
    replace a released version.
  - **Caches** (10 GB for the repository; a run reads only its own ref's and `main`'s) are written on `main` alone.
    - NuGet: one per system (job `nuget`, only when the packages changed), `~/.nuget/packages`, keyed over
      `Directory.Packages.props`, the project files and the tool manifest. macOS has none and downloads.
    - Docker layers: `type=gha`, one scope per image, written by `images`. `e2e` and `compat` build from those scopes (read
      only: they build amd64 alone and would drop the arm64 layers), then run with `ASYNC_E2E_PREBUILT=1`.
    - Both Dockerfiles compile on `$BUILDPLATFORM` (a portable publish without apphost for the server, `-a $TARGETARCH`
      for the CLI), so arm64 never compiles under QEMU; only the server's runtime `apt-get` is emulated. `VERSION` is
      copied after the restore, so a version bump keeps the restore layer.
  - **Job order:** `plan`; `test`, `e2e`, `compat` and `agent-desktop` (Windows, macOS); `package`, `android` and `ios`;
    `emulator`; `images`; `release` and `testflight`. A failing commit builds no packages, APK or images, and a tag publishes images only when every package is there.
    Every job has a time limit (GitHub's own is 6 hours).
    Tests of Android-only logic that use real Unix paths (`/storage/emulated/0`) return early on Windows.
  - The `test` job builds Release with `-warnaserror`, starts `docker-compose.test.yml` with `up -d --wait` (every
    server healthy) and runs `dotnet test --no-build` with the GitHubActionsTestLogger: failed tests appear as
    annotations and in the job summary, readable without access to the raw logs. The TRX (`test-results`) and,
    on failure, the test servers' logs (`test-server-logs`) are uploaded as artifacts
    (`gh run download <run> -n test-results`). It then type-checks and lints the UI.
  - Runners are pinned (`ubuntu-24.04`) rather than `ubuntu-latest`, so a runner image change happens in a commit;
    actions are on their Node 24 majors.
- **API-level tests** (`src/ASync.Tests/Api`, `[Trait("Category", "Api")]`): `WebApplicationFactory<Program>` runs the
  real server (every controller, the auth pipeline, EF Core, migrations) against a database of its own on the
  PostgreSQL of `docker-compose.test.yml` (`ASYNC_TEST_POSTGRES`, printed by `scripts/test-backends-env.sh`; dropped
  afterwards; skipped without the variable, like the storage tests). A real PostgreSQL rather than an in-memory
  provider because the usage upserts, constraints and queries are the production ones; the container is part of the
  test stack CI already starts, so Testcontainers would add a dependency without adding coverage. Background jobs
  are off, and so are the automatic 400s for invalid bodies, so each action's own ownership check is what answers.
  `ApiSecurityTests` reads the routing table (`EndpointDataSource`), classifies every endpoint by its `[Authorize]`
  roles (anonymous, any signed-in caller, people, admins, devices; an endpoint for both people and devices fails the
  test) and checks: anonymous → 401 except the listed open endpoints; a device token → 403 on every people's
  endpoint; a person's token → 403 on every device endpoint; a non-admin → 403 on admin endpoints; another person
  (or their device) → 404 on every endpoint with an id of someone else's folder, back-end, device, code, channel,
  purge, snapshot or upload. A new route parameter fails the test until it is mapped to another user's resource, a
  new anonymous endpoint until it is listed. `ApiQuotaTests` covers quotas over HTTP.
- **Agent and desktop app on Windows and macOS** (job `agent-desktop`, `windows-2025` and `macos-15`): builds
  async-cli, the agent, the desktop app and the tests with `-warnaserror` and runs `src/ASync.Tests/Agent` (no Docker
  there): the control protocol over a named pipe or a socket, the lock, routing, service files, DPAPI on Windows; and
  `src/ASync.App.Tests` (view models, headless views). Releases wait for it. Installing a real service and running the
  real app are only exercised on Linux (`scripts/smoke-agent-service.sh`, `scripts/smoke-desktop.sh`, run by hand: CI
  runners have no user systemd manager).
- **App tests** (`src/ASync.App.Tests`) run on xunit v3 (Avalonia.Headless.XUnit 12 needs it), apart from
  `ASync.Tests` (xunit v2); the `test` job runs them too, with a TRX (the GitHubActions logger clashes with v3's test
  platform).
- **Desktop packages and the GitHub Release** (jobs `package` and `release`; details in "Installers and updates (M3-3)"):
  - `package` (the targets whose sources changed): a matrix of the five targets on their own OS (linux-x64 on
    `ubuntu-24.04`, linux-arm64 on `ubuntu-24.04-arm`, win-x64 and win-arm64 on `windows-2025`, osx-arm64 on
    `macos-15`) runs `scripts/package.sh <rid>` (vpk from `dotnet tool restore`, nfpm downloaded on Linux) and uploads
    `pkg-<rid>-<version>-<hash>`. It first downloads the channel's latest published release (`vpk download github`) so
    vpk makes a delta package. Signing steps run only when their secrets exist (`HAS_*` job variables, since `if:`
    cannot read secrets): Windows imports a .pfx and passes signtool parameters, macOS builds a temporary keychain
    with the Developer ID identities and a `notarytool` profile. linux-x64 also runs `scripts/smoke-packages.sh`.
  - `release` (tags only; needs every job before it): collects every target's files, only this
    release's Velopack files (by `assets.<rid>.json`, with `releases.<rid>.json` and `RELEASES-<rid>` filtered to them),
    writes `SHA256SUMS`, and creates the GitHub Release for the tag, **published**, with the version's release notes plus a
    download table (`gh release create --verify-tag`; a re-run uploads with `--clobber` and publishes a draft with
    `gh release edit --draft=false`). Installed apps see it at once (their update check reads published releases). Until
    v0.1.6 it was a draft that a person published.
  - Docker images are published as before; the workflow is validated with `actionlint` (and shellcheck).
- **Android** (job `android`, `ubuntu-24.04`, when its sources changed): .NET 10 with the `android` workload,
  Temurin 17, the SDK parts from the project's `InstallAndroidDependencies`, then `scripts/package-android.sh --aab`;
  uploads `pkg-android-<version>-<hash>` (the APK and AAB). The release keystore comes from the secrets `ANDROID_KEYSTORE` (base64),
  `ANDROID_KEY_ALIAS`, `ANDROID_STORE_PASSWORD`, `ANDROID_KEY_PASSWORD` (optional: defaults to the store password, as in a
  PKCS12 keystore) when they exist (`HAS_ANDROID_KEYSTORE`); without
  them the APK is signed with the runner's debug keystore, so each build has another signature and cannot update an
  installed one. `release` waits for it and attaches the APK and AAB (no Velopack feed: the loop skips them).
- **Android smoke test** (job `emulator` in `docker-publish.yml`, task P1): `scripts/smoke-android.sh` on an emulator
  (`reactivecircus/android-emulator-runner`, API 35 `default` x86_64, Pixel 6, KVM on `ubuntu-24.04`) with the server stack
  in Docker, async-cli and the ntfy app from F-Droid. It installs the very APK the release publishes (the `android` part, from
  whichever run built it). Uploads `android-screenshots` and `android-logs` (logcat, the server, the script's logs). Runs when
  the Android app, the shared client code or the server's phone parts (below) changed; `ci/<task>-only-android` for a quick try.
- **The server's phone parts** (`PHONE_SERVER` in `ci-parts.mjs`): pairing and signing in, the live connection, push, browsing a
  device, the photo, contact and calendar lists. Only these server files start the emulator and the simulator; `test`, `e2e`
  and `compat` cover the rest with the same client library. A new endpoint only the phones use has to be added there.
- **iOS** (`.github/workflows/ios.yml`, task 21): GitHub's macOS runners are the only Mac; they cost nothing for a public
  repository (a private one pays per minute), but they are slow and few, so each state of the sources is built and tested once:
  - **Called by `docker-publish.yml`** (job `ios`; `ci/<task>` branches, `main`, pull requests, tags) after the Linux tests, when
    the part `ios-sim` (the smoke test) or `ios` (the .ipa files) has new sources. Its Linux `check` job comes first:
    `scripts/check-ios.sh` and `IosTests`. `ci/<task>-only-ios` runs the smoke test alone, without a proof.
  - **`ios-ci/**` branches** run the same by themselves, for what only the smoke test has: `ios-ci/<task>-screenshots` and
    `ios-ci/<task>-only-background` (below). Delete the branch afterwards. `workflow_dispatch` is for a person.
  - **Version tags** start no Mac when the branch or `main` did the work: the release takes the unsigned .ipa like every other
    package, and the job `testflight` (Linux) decrypts the signed one and uploads it (`scripts/testflight.cs upload`, App Store
    Connect's build uploads API). If that fails, `testflight-mac` sends the same file with `altool`. Both first ask whether
    TestFlight has the build, so a tag's run can be run again. `testers` follows (below). The release waits for none of the three.
  - **Two Mac jobs side by side** (`xcode-27`, pinned with its Xcode, `/Applications/Xcode_27.2.app`, and the ios workload through
    the workload set `10.0.116.1` (the CLI's spelling of the NuGet package version 10.116.1) = Microsoft.NET.Sdk.iOS 27.2.10029,
    which needs Xcode 27.2; `check-ios.sh` uses the same reference pack: move the four together; the image also has a .NET 11 SDK
    whose workload manifests clash, so the jobs pin the 10.0.1xx SDK they installed with a global.json, not committed). Apple
    takes only iOS 27 SDK builds from April 2027.
    - **`simulator`:** `IosTests` on macOS, the simulator build (`scripts/package-ios.sh --simulator`), **`scripts/smoke-ios.sh`**:
      the server built and run natively with PostgreSQL from Homebrew (macOS runners have no Docker; a CI-only exception to "the
      server only in Docker"), the app in a new simulator (`xcrun simctl`, booted while the app builds), driven through its
      automation socket. Uploads `ios-logs` (server, PostgreSQL, the app's stdout and agent log, the simulator's log), and
      `ios-screenshots` only for a branch with "screenshots" in its name or a manual run that asks for them.
      The simulator's app is compiled ahead of time like the device's, which is most of the build's time. Interpreted
      (`MtouchInterpreter=all`) it builds faster, but froze in the background, where iOS gives it little CPU time, and iOS ended it.
    - **`device`:** one compile for both files: the **unsigned .ipa** (`scripts/package-ios.sh`, Release for `ios-arm64` with
      `EnableCodeSigning=false`, zipped as `Payload/ASync.app`), then the signed one, which only signs what was compiled (seconds), then
      `altool --validate-app`. Both are kept as `pkg-ios-<version>-<hash>`, the signed one only encrypted
      (`scripts/ios-ipa-crypt.sh`, the secret `IOS_ARTIFACT_KEY`): artifacts of a public repository are public, and its profile
      names the account's holder. Replacing the key only means building the .ipa files again.
  - **One part of the smoke test:** a branch `ios-ci/<task>-only-background` (also `photos`, `contacts`, `files`, several joined with
    "-") runs the base (server, enrolling, the first folders) and just those parts (`ONLY` of `scripts/smoke-ios.sh`), without the unit
    tests and the device job. For trying a fix; it leaves no proof, so a release still needs the whole test.
  - **Built once:** the simulator's app is kept as the artifact `ios-app-<hash>` (30 days; the hash of only what the app is built
    from), before the test runs. A run with the same hash takes it and skips the workload and the build: changes to the test, the
    workflow or the server do not wait for one.
  - **Versions:** `VERSION` is X.Y.Z. CFBundleShortVersionString is X.Y and CFBundleVersion X.Y.Z (Apple takes at most three
    numbers), so builds that differ in Z are one version in TestFlight. `scripts/testflight.cs next` gives the first Z that
    TestFlight does not have; it is written into VERSION only in the job.
  - **Public testers:** internal groups get every build by themselves, external ones do not. After an upload the `testers` job
    (Linux, `scripts/testflight.cs release`) waits for Apple's processing, writes "What to Test" from the release's section of
    `RELEASE_NOTES.md`, adds the build to every external group and submits it for TestFlight review; Apple hands it out when
    approved. Runs that are no release do it with `--dry-run`, which only reads.
  - **TestFlight refresh** (`.github/workflows/testflight-refresh.yml`): builds expire after 90 days. On the 1st, 11th, 21st and 31st
    it asks App Store Connect for the newest build's age (`scripts/testflight.cs due --days 79`, on Linux) and when due calls
    `ios.yml` with the last tag: device job only, upload (`altool`, it is on a Mac anyway) with Z raised, no tag, commit or GitHub Release. Pushes to `ios-ci/**` only
    run the look. Each scheduled run enables its own workflow again, because GitHub switches schedules of a public repository off
    after 60 days without activity (whether this counts is not documented by GitHub: if it ever is switched off, GitHub writes an
    e-mail and *Actions → TestFlight refresh → Enable* brings it back).
  - **Runner shortage** (`.github/workflows/rerun-on-capacity.yml`): GitHub sometimes gives a job no hosted runner (macOS arm64
    above all); it ends as cancelled after about 15 minutes without a step, with the annotation "not acquired by Runner of type
    hosted", and the run fails. When "Build, test and release" or "iOS" fails and every failed job is of that kind (or was
    cancelled before starting because it follows one), the workflow runs `gh run rerun --failed` (the jobs that need them, the
    release among them, run again too), up to the third attempt. A real failure is never re-run. The package jobs have
    `timeout-minutes: 30` (they take 3-5).
  - **Signing and TestFlight** are skipped until their secrets exist (`HAS_IOS_SIGNING`, `HAS_APPSTORE_API` job
    variables, since `if:` cannot read secrets). `scripts/apple-signing.cs` makes them with the App Store Connect API (Admin key):
    it checks the App IDs, capabilities and app record, creates the certificate and both profiles (checking that they hold the app
    group and push; the API cannot create groups or the app record) and runs `gh secret set`; files in `.secrets/`, ignored.
    `PrivacyInfo.xcprivacy` (app and extension) is the privacy manifest.
    The secrets: `IOS_DISTRIBUTION_P12` (base64) and `IOS_DISTRIBUTION_P12_PASSWORD` go into a
    temporary keychain, `IOS_PROVISIONING_PROFILE` (base64) is installed by its UUID, `scripts/package-ios.sh --signed` publishes a
    signed .ipa, and the tag's upload uses an App Store Connect API key
    (`APPSTORE_API_KEY_ID`, `APPSTORE_API_ISSUER_ID`, `APPSTORE_API_KEY_P8`). Until then APNs and the File Provider extension
    must work signed and degrade cleanly unsigned. The File Provider extension (task 25) needs its own profile
    (`IOS_FILEPROVIDER_PROVISIONING_PROFILE`, for `ua.pp.chds.async.fileprovider`; `HAS_IOS_SIGNING` needs it too), and both App
    IDs the App Groups capability with `group.ua.pp.chds.async`. Every build embeds the extension (`PlugIns/ASyncFileProvider.appex`,
    its size printed by `package-ios.sh`); the unsigned .ipa has neither the group nor a domain.
  - Validated with `actionlint` (1.7.12, which does not know the label `xcode-27` yet) and shellcheck.
- **Not yet:** winget/Homebrew/Flathub listings, an apt/dnf repository (the .deb/.rpm are downloads), MSIX, the App Store.
- **Android:** the sideloadable APK (above) for now; later a Play AAB and an F-Droid build, both with UnifiedPush.

## Milestones and current stage

1. **M0 — scaffold (done, v0.1.0).** Solution, central packages, server with auth (local and OIDC), devices
   and provisioning (QR/enrollment code, device code, challenge sign-in, revocation), React UI (sign-in,
   devices, approval page, users), Docker, compose, CI, docs.
2. **M1 — engine and storage (done, v0.1.0).** `ASync.Engine` (repository and plain layouts, backup and
   restore, retention, prune, check), the five storage back-ends with a conformance suite against real
   servers, and back-end management (API and UI).
3. **M2 — sync over the CLI (done).** The sync protocol (storage gateway, leases, live events) and `async-cli`
   (enroll, Backup, Mirror, TwoWay, end-to-end encryption, restore), the `async-cli` Docker image, the
   end-to-end test in CI, and the web UI for folders and for browsing and downloading snapshots.
   "Before M3: gaps to close" is done too (items 1–7).
4. **M3 — desktop app (done):** Avalonia, background service, tray, installers, auto-update.
   - **M3-1 agent service (done):** the agent as a systemd/launchd/Task Scheduler/Windows service
     (`async-cli service`), the local control channel (`ASync.Agent.Control`), CLI routing and the single-instance
     lock, progress reporting, secrets in DPAPI and the Keychain. Verified on Linux (unit tests, smoke test with a
     real user unit); on Windows and macOS compiled, with CI jobs for the agent's unit tests, but never installed
     or run there. Left open: the system-wide Windows Service runs as LocalSystem (its identity is the machine's);
     no libsecret on Linux; the Keychain binding uses the deprecated SecKeychain API.
   - **M3-2 desktop app (done):** `ASync.App` (shared Avalonia 12 views and view models) and `ASync.App.Desktop`
     (async-desktop: window, tray, single instance, start at login, notifications, installs and is the agent service),
     the control operations `enroll`, `device-code` and `forget`, folder alerts from the server, conflict counts.
     Verified on Linux: view-model and headless view tests, and `scripts/smoke-desktop.sh` (the real app under Xvfb with
     the real user service and server). On Windows and macOS compiled in CI, where the view-model and headless tests
     also run; the tray, notifications, start at login, the folder picker and the service install there were never run.
   - **M3-3 installers and auto-update (done):** `scripts/package.sh` (Velopack Setup.exe, .pkg/.dmg, AppImage; nfpm
     .deb/.rpm for the app and the CLI; CLI archives), the app's update check and consented install with the agent
     restart, uninstall of the agent service with the app, the Windows toast app id, the CI `package`/`release` jobs
     (draft release), unsigned builds with signing that turns on with secrets. Verified on Linux: the .deb and .rpm in
     Debian/Fedora containers, the AppImage under Xvfb including an update A → B with the agent service restarted. Windows
     and macOS packages are only built in CI, never installed or run (Setup.exe, the uninstall hook, toasts under the app
     id, the .pkg/.dmg, `LSUIElement`, their updates). Left open: signing certificates, store/repository listings.
5. **M4 — mobile:** iOS and Android heads, photos, contacts and calendars, BG tasks, push relay, wake-ups for
   overdue devices. **← current stage.**
   - **M4-1 Android app foundation (done):** `ASync.App.Android` with the agent in-process (`InProcessAgentConnector`,
     `ControlEventHub`), the device key in the Android Keystore and the store sealed with a Keystore AES key, the local
     file tree abstraction (`ILocalTree`) with a SAF implementation, enrollment by code, link, QR scan and device code,
     foreground sync, the APK build and CI job (see "Android app (M4-1)" and "Local file trees"). Verified on an Android 15
     x86_64 emulator (software Keystore, no StrongBox) against a real server stack: `scripts/smoke-android.sh`, 45 checks
     (device code, an opened pairing link, the scanner opening, enroll by code with the Keystore signature accepted, the
     sealed store, the real system picker with Allow, the tree contract 14/14 on SAF, TwoWay both ways with a second
     device including an edit, a delete and a 200 MB file, an idempotent second run, pause/resume, Back, a Backup folder
     restored byte for byte by `async-cli`, a restart). Only compiled: the arm64 build, StrongBox and TEE keys (no such
     hardware in the emulator), decoding a real QR code with the camera (the emulator's camera shows a synthetic
     scene; the decoder path is shared with nothing else), notifications, Open folder in a Files app. Found on the way:
     on the emulator a request in flight failed as soon as the app went to the background (the system logged "Destroyed
     live tcp sockets" for its uid), so syncing with the app closed needs the foreground service/WorkManager of the next
     task; a fresh install's first connection can be cut the same way (the smoke test waits a moment).
   - **M4-2 Android background work and UnifiedPush (done):** WorkManager periodic work per folder with its run
     conditions as constraints, expedited wake-ups, the transfer keeper (a dataSync foreground service with progress and
     Cancel), the battery-optimisation prompt with makers' hints, the local "nothing synced in N days" reminder, the
     settle time for just-modified files, run conditions on `FolderDevice` (web UI, apps, desktop agents where the OS can
     tell), the UnifiedPush connector on the phone and the server's wake-ups (`Push__Mode=UnifiedPush`, now the default),
     see "Android background work (M4-2)", "Run conditions" and "Push". Verified on the Android 15 x86_64 emulator
     (`scripts/smoke-android.sh`: all 84 checks of the last full run passed, with the phone-only follow-up below): the
     device code approved on a computer (the phone's browser stays closed), a new end-to-end folder set up in the app and
     restored by `async-cli` with that passphrase, the notification and foreground service during a 200 MB transfer
     (which also continued an interrupted upload), the battery prompt and the system's question, the folders' jobs, a
     file arriving through the folder's periodic job in a process the system started after `am kill`, a Wi-Fi-only folder
     waiting on mobile data (job CONNECTIVITY unsatisfied, a wake-up deferred, nothing downloaded) and running once Wi-Fi
     was back, UnifiedPush through the real ntfy app and an ntfy server (endpoint registered, the killed app woken by a
     change on another device, the server recording the delivery), the reminder. Only compiled or reasoned about: Android
     12+ refusing the foreground service from the background without the exemption (the exemption was granted early in
     the run), Android 15's 6-hour dataSync limit, expedited work's foreground notification on Android 11 and older, the
     charging and battery rules on the emulator (always "charging"), FCM, other distributors than ntfy, the desktops'
     Windows/macOS power readings.
   - **M4-3 Android documents provider (done):** ASync's folders in the Files app and every document picker, fetched on
     demand: `DocumentCatalog` (BCL, `ASync.Client.Core/Documents`) behind `AsyncDocumentsProvider`; TwoWay folders
     writable through `PlainStore` as a sync writes, Mirror read-only, Backup snapshots as read-only directories, a
     bounded cache plus proxy file descriptors for large files, change notifications, search, recents, thumbnails (see
     "Android documents provider (M4-3)"). Verified on the Android 15 x86_64 emulator (`scripts/smoke-android.sh`, all 102
     checks of the full run passed; the UnifiedPush part skipped there for want of the ntfy APK, unchanged since M4-2):
     the 27 provider checks (the shell refused without MANAGE_DOCUMENTS and without a grant, roots, listings, a cached
     read and a 200 MB proxy-descriptor stream byte for byte through another process, create/write seen by `async-cli`
     and in the phone's own synced copy with a version kept and no conflict copy, rename, new directory, copy, delete to
     the trash, search, recents, a thumbnail, snapshots and their trees read cached and streamed, a write into a snapshot
     refused) and the real Files app and picker for the screenshots. Only compiled or reasoned about: other apps opening
     and saving through a picker grant (the shell's grant stands in), `notifyChange` refreshing an open Files window on
     another device's change (the URIs are notified; not observed in DocumentsUI), the cancel action for provider
     transfers, a save failing offline, Android versions before 15.
   - **M4-4 Android All files access (done):** folders anywhere on the phone, volume roots and Download included:
     `MANAGE_EXTERNAL_STORAGE` with a one-screen explanation and the system page, ASync's own picker over real paths and
     the volumes' labels, `GuardedTree` over `FileSystemTree` (stops safely when the permission goes, Android/data and obb
     left out), real paths on the server as people read them, SAF folders offered their real path with the sync state kept
     (see "Android: All files access"). Verified on the Android 15 x86_64 emulator (`scripts/smoke-android.sh`):
     a full run on a fresh emulator (128 checks, the UnifiedPush part skipped without the ntfy APK) passed every check
     of the background sections and all 31 of the new section, and failed 5 documents-provider checks that all hang on
     one intermittent rename failure (below); a second pass with the background sections skipped passed all 113 checks.
     The new section covers: the explanation, the system page with its switch, the in-app picker at the internal
     storage's root (Download offered) and at the virtual SD card's root, Android/data and obb hidden, the tree contract
     14/14 on the real path, TwoWay both ways with `async-cli` at the SD card's root, nothing of Android/data synced, a SAF
     folder switched to its real path with "0 up, 0 down, 0 deleted" (and back to SAF by hand: the same), revoked (the
     test sets the uid's appops mode as the Settings switch does: the package's alone is overridden; Android stops the
     app's process) → "All files access was turned off" in the app and in a WorkManager wake-up with the process killed,
     nothing deleted on either side, turned on again → syncs. Found on the way: the picker's folder names were white on
     the light theme's white card (a headless test checks the colour now).
     **Documents provider, two intermittent failures (M4-3 code):** "a replaced file keeps a version" failed once
     because the automation's `docs write` answered before the save had started: the provider uploads from the
     descriptor's close callback, which Android runs on the provider's handler thread after the writer's close()
     returned, so `PendingWrites` could still read 0. The test now waits for the provider to have handled the close
     (`AndroidDocuments.ClosesHandled`) before waiting for the upload; it passed in every run since. A rename once failed
     with a FileNotFoundException whose message the trimmed build hid; it passed in the next pass and in 40 repetitions of
     the sequence (create, write, replace, version check, rename) with the folder's own copy at its real path and on its
     SAF tree, with and without waiting for that copy to follow. Cause not found; the automation now answers with the Java
     message and the check prints the provider's log, so a recurrence says why. Only compiled or reasoned about: Android
     8–10's storage permission and legacy storage, real USB drives and SD cards (the emulator's virtual SD card stands in),
     an OEM Settings without the per-app page (the fallback page).
     Next: the VFS on the desktops (Cloud Files, File Provider, FUSE), photos/contacts/calendars, iOS.
   - **M4-12 iOS contacts and calendars (task 24, done):** see "Contacts and calendars" → "iOS contacts and calendars (task 24)":
     the Contacts framework and EventKit behind `ICNContacts` / `IEventKit`, containers and calendars as the accounts, labels both
     ways, content-derived contact versions (unchanged photos never read again), EventKit's occurrences turned back into series with
     moved occurrences as exceptions and deleted ones as inferred EXDATEs, rules both ways, restores into the original, a same-named
     or a chosen account or calendar; no server, Contracts or format change. Verified in CI run 44245116136 (iOS 26.5 simulator,
     `scripts/smoke-ios-collections.sh`, every one of the run's 125 checks): access through simctl's grants (no TCC workaround needed
     here), the label constants, the live lists over the hub (Birthdays left out), both backups checked offline with async-cli (the
     card's labels, photo and group; the standup's zone, rule, EXDATE and RECURRENCE-ID), a changed contact's own run reading only that
     card, everything deleted and restored (the group, the series' changes, the alarm), a second restore adding nothing, real limited
     contacts access, and task 22's "task result" check no longer racing. Runs 44233286871 and 44239395512 found a moved occurrence
     listed with its own identifier and UID, the plain "Apple Watch" label and the list's count. Screenshots:
     `docs/screenshots/ios-contacts-*.png`, `ios-calendars-*.png` (the web UI's lists: `*-web-*`). Not exercised: a real iPhone,
     iCloud, Exchange or CardDAV accounts, iOS 15–16's calendar permission.
   - **M4-11 iOS photos (task 23, done):** see "Photos and videos" → "iOS photos (task 23)": PhotoKit behind `IPhotoKit`, the
     mapping (ids, user and smart albums, roles, per-resource times, sizes), streamed reads, iCloud-only originals left for a
     later run (never taken for deleted, the folder's Wi-Fi rule and a local setting), limited access with the system's picker, a
     debounced change observer, restores with Live Photo pairs and albums; no server, Contracts or format change. Verified in CI
     run 44223187756 (iOS 26.5 simulator, `scripts/smoke-ios-photos.sh`): every photo check, among them the album list over the
     hub, a backup checked offline with async-cli (byte-identical originals, `ios-photokit` sidecars with both albums and the
     location), real limited access, the observer's own run, an older snapshot keeping a photo taken out of its album, restores
     with the photos there and into a wiped library, twice without duplicates. Runs 44200303312, 44204556721, 44209926263,
     44214575368 and 44218918486 found the simulator's permission problem (TCC auth version 2, see the gotchas), the simulator's own
     sample photos and iOS's launch-time limited-access alert. Task 22's "task result" check failed in runs 3 to 6 (the hub event
     ran the folder first, or `lastTask` was read before the task wrote it): a race in that check, not in the photo work. Not
     exercised: a real iPhone, a real iCloud library, Live Photos, edits and RAW on a device (the Linux tests cover their mapping
     and restore), deleting a photo (iOS asks for confirmation).
   - **M4-10 iOS background work (task 22, done):** see "iOS background work (task 22)": BGTaskScheduler refresh and processing
     tasks from `BackgroundPlanner`, the agent's own interval off, background time around runs, run conditions from
     NWPathMonitor/UIDevice/Low Power Mode, the reminder (provisional notification authorization), the shared background card in
     iOS's words, *Back up now* (quick action, `async://sync`), APNs registration only with the entitlement and silent pushes in
     the app; the server sends APNs itself in `Push__Mode=Direct`. Verified in CI run 44187660063 (simulator); background
     `NSURLSession` uploads came with v1.9.0 ("iOS uploads by the system"); the hosted relay still needs our hosting and Apple account.
   - **M4-9 iOS foundation (task 21, done):** `ASync.App.iOS` (see "iOS app (task 21)"): the agent in-process, the device
     key in the Secure Enclave, the Keychain-sealed store, folders in the app's Documents and picked folders as
     security-scoped bookmarks, enrollment by code, link, QR scan and device code, adding folders from the app, the web UI
     browsing the app's Documents; `scripts/check-ios.sh` (Linux), `scripts/package-ios.sh`, `scripts/smoke-ios.sh` and
     `.github/workflows/ios.yml`. Verified on an iOS 26.5
     simulator (iPhone 17) in CI against a native server: every check of `smoke-ios.sh` (runs 44160695773 and 44167814039, about 40 each): a pairing link
     filling the form (also one opened through iOS's own URL routing), the device-code flow, sign-out deleting the Keychain
     key, enrolling by code with a **Secure Enclave** key (the simulator on Apple silicon has one) whose converted
     signatures the server accepts, the sealed store, a TwoWay folder in `~/Documents/Sync` both ways with `async-cli` (an
     edit, a delete), the web UI's browsing (Documents listed, Library refused), the real document picker shown, a Backup
     through a bookmark, the local tree contract 14/14 on bookmarked directories (`BookmarkTree`), *New folder…* from the
     app, a restart. Found on the way: .NET has no Unix domain sockets on iOS (the automation is on loopback TCP),
     `simctl openurl` makes iOS ask "Open in ASync?" (the test opens the link from inside the app), the macOS image's .NET
     11 SDK clashes with the ios workload (the job pins its SDK), simulator builds need ad hoc signing for the
     entitlements, the workload set's CLI spelling (`10.0.111.1`). Not exercised: a real iPhone (the unsigned .ipa is built,
     31 MB, not yet installed with SideStore), the camera scanner (no camera in the simulator), a folder in iCloud Drive or
     another provider (only bookmarks inside the app's container), notifications.
   - **M4-8 Contacts and calendars (task 20, done):** Contacts and Calendars folders: Backup folders of the phone's address book and
     calendars, all or chosen accounts / calendars (and "events since"), set in the web UI (the lists asked from the phone live over the
     hub, or its last reported lists) or in the app; one vCard 4.0 per contact with its photo, one iCalendar file per event with its
     exceptions, alarms and attendees, in a permanent `<account|calendar>~<id>/<name>~<id>` tree with account.json / calendar.json,
     deterministic (unchanged entries stored once), contacts incremental by the provider's version; changes start a backup (contacts and
     calendar content triggers); READ asked with an explanation, WRITE only for a restore, which imports into the original or a chosen
     account / calendar, skipping what is there and never deleting; `async-cli restore` writes plain .vcf / .ics; the web snapshot
     browser downloads an account as one .vcf and a calendar as one .ics. See "Contacts and calendars (task 20)". Verification:
     unit tests (`ASync.Tests` 638 passed, with the PostgreSQL API tests and
     the storage containers; `ASync.App.Tests` 157 passed), `scripts/e2e-sync.sh` (324 checks passed), the web selection in Chrome
     at 1280 and 390 px, light and dark (screenshots, against a throw-away stack with a phone that reported its lists). The Android
     smoke test (`scripts/smoke-android-collections.sh`, Android 15 x86_64 emulator, `SKIP_BACKGROUND=1 SKIP_PHOTOS=1`): its third
     run passed every contacts and calendars check — the permission's explanation and the read-only question, live lists, both
     backups, the vCards byte for byte (Unicode, Carol's photo), the .ics files (UTC; zone, rule, reminder and moved occurrence),
     the merged .vcf / .ics downloads, the contacts content trigger's own backup with the unchanged contact deduplicated, no empty
     snapshot after a wipe, the contacts restore (WRITE only then, 2 restored, then 2 skipped, the phone's own contacts untouched),
     the calendar restore by UID — except two: the tree check's expected order (a locale `sort`; fixed to `LC_ALL=C`) and the
     restored series came back without its moved occurrence (the exception insert now sends only what an occurrence changes and
     reports a refusal). The fourth run, with both fixes, was stopped by Claude Code for low memory before it reached this section:
     **the restored exception and the full smoke run (with photos and background sections) are still to be run**, and so are the
     Android screenshots.
   - **M4-7 Photos and videos (task 19, done):** Photos folders: a Backup folder of the phone's photo library, all of it or chosen
     albums with filters, set in the web UI (the album list asked from the phone live over the hub, or its last reported list) or in
     the app; originals as they are with a JSON sidecar each in a permanent `<year>/<month>/<name>~<id>` tree, deduplicated across
     albums and renames, incremental by id, size and time; new photos start a backup (MediaStore content trigger); the permissions
     of Android 13/14 (partial access explained) and the location kept; restore into the library skipping what is there;
     `async-cli restore` writes plain files and sidecars. See "Extra data sources". Verification: the Android smoke test (with its photos part, `scripts/smoke-android-photos.sh`) passed 199/199 checks in its fourth run.
   - **M4-6 Adding folders from the apps (task 18, done):** *New folder…* and *Add to a folder…* in the shared app
     (Android and desktop), device endpoints gated by the per-device *May add folders* (Devices page; on for one-time
     codes and the device-code flow, off for reusable codes and older devices), "added from <device>" in the web UI; the
     Docker agent's `/config` no longer a browsing starting point. See "Adding folders from the apps" (verification there
     and in the task's report).
   - **M4-5 Browsing a device's folders from the web (task 17, done):** the device-folder form's *Browse…* asks the
     device itself, over the hub (SignalR client results), to list a directory; starting points per platform, symlinks
     shown not followed, unreadable directories marked, 2000 entries, new folders; owner only, rate-limited, nothing
     stored; per-device setting (apps' Settings, `async-cli browsing`, `--no-browse`/`ASYNC_ALLOW_BROWSE=0`); an asleep
     phone woken by a `browse` push (see "Web UI: browsing a device's folders"). Verified: unit and API tests (a real hub
     client answering the client result through the test server), `scripts/e2e-sync.sh` (312 checks: browsing a running
     CLI agent, a folder created and attached at the picked path and synced into, turned off and on), the Android smoke
     test on the Android 15 x86_64 emulator with ntfy (153 checks, all passed: the clear 409 without All files access,
     the storage root and Android/ without data and obb with it, Android/data refused, and the app's process killed →
     browsing woke it through ntfy, it connected and answered in 2 s without running folders), the web picker in Chrome
     at 1280 and 390 px against an `async-cli` container (screenshots). Only compiled or reasoned about: Windows paths on
     a real Windows agent (the path rules are unit-tested as strings), macOS /Volumes, a desktop agent service answering
     (the same `AgentRuntime` as the CLI agent the e2e test browses).
     **ASync.App.Tests flake** (1 failure in 22 runs on main, name not captured): not reproduced in 130 runs here (30
     plain, 30 right after `ASync.Tests` and under its load, 30 with every core busy, 20 next to a Docker build, 20 after
     the fix). A real race was found that can cause it: the fakes recorded calls in plain `List<T>`s that the shell's
     thread-pool continuations append to while tests enumerate them (`Assert.Contains`, `Assert.Equal` → "Collection was
     modified"). They are a lock-protected `CallLog<T>` now, whose enumeration is a snapshot; also the event list an
     in-process subscription test fills from another task.
   **Cleanup series (C1–C7, D1–D2, v0.1.10, done):** the same product with fewer screens, options and lines, one
   look across web and app, no code for older clients, and the open layout for every new folder (D1/D2). Its records
   and final report are in `docs/orchestration/cleanup/`.
6. **M5 — hardening:** OpenTelemetry, and whatever is left of the gap list below. Later: Google Drive,
   OneDrive and Dropbox adapters.

### Before M3: gaps to close

Found by comparing this document with the code. They are listed in the order they will be done; the desktop
app starts after them, because it would otherwise be built on the same holes.

1. **Prune and check never run. — Done.** `async-cli prune` and `check`, a per-folder schedule run by the
   server (Transport) or a device's agent (end-to-end), and the last results on the Folders page. See "Prune
   and check" under "Sync". A failed check or prune is now also an alert (item 3).
2. **Transport repository key recovery. — Done.** A recovery key per Transport Backup folder (shown at
   creation, re-issued by the owner after re-entering their password), offline `snapshots`/`restore --repo`,
   taking a repository over on a new server with its recovery key, and `secrets export-folder-keys` for
   admins. See "Recovery of Transport folders" under "Repository layout". Left open: folders created before
   v0.1.4 stay database-dependent until their owner makes a key (the Folders page asks them to).
3. **Server-side overdue detection and alerts. — Done.** `AlertScheduler` finds overdue and failing devices
   and failed checks and prunes, keeps one incident per problem, and tells the person by webhook, ntfy or
   e-mail (once, again when it is fixed, and as a daily reminder). It needs no push: `Push__Mode=None` (the
   default) is a complete setup. See "Overdue detection and alerts" under "Background work and wake-ups".
   Left open: webhook/ntfy addresses can reach the server's own network (the SSRF gap of storage back-ends);
   no per-folder grace (per person only); devices are not woken up (M4).
4. **Account and folder housekeeping. — Done.** Own-password change (`POST /api/auth/password`, the *Account*
   page; other browsers signed out), user deletion by admins (devices revoked first, everything of theirs
   removed in one transaction), and deleting a folder's stored data on request as a background job that never
   leaves the folder's root (`PurgeJob`, `GET /api/purges`). See "Auth" and "Deleting folders and users". Left
   open: other browsers' open tabs keep their access token for up to 15 minutes after a password change; the
   physical-overlap check goes by settings as typed; the display name still has no UI.
5. **Web UI for Mirror/TwoWay files, versions and trash. — Done.** *Files* on these folders: browse and download
   the current files (ZIP for directories), each file's versions, a "files with versions" view, and the trash
   grouped by time; restore versions and trashed files (conflicts: refuse, keep both or replace) under the
   folder's lease, then `folder.changed`; empty the trash. See "Web UI: files, versions and trash of plain
   folders". Left open: a Mirror Upload device undoes a restore on its next run (only warned about); no
   restore of a whole directory as of a point in time (files are restored one by one or by trash group); the
   listing is per directory, with no search.
6. **Large files in plain folders. — Done.** Files over 32 MB go through the gateway in 16 MB parts, each
   stored on the back-end as it arrives and acknowledged (S3 multipart uploads; offset writes into a hidden file
   on Local, SFTP and SMB; staged part files on WebDAV), and are put in place atomically at the end. An
   interrupted upload continues with the missing parts, also after an agent or server restart (sessions in the
   database, keyed by device, path, size and mtime); idle ones are aborted after a day. Downloads continue from
   their partial file. S3 moves over 5 GiB use a multipart copy; SFTP and SMB reads stream. The plain PUT stays
   for small files and is capped (`Uploads__MaxSinglePutMB`). See "Large files" under "Sync". Left open: WebDAV
   and >5 GiB S3 moves do their long work inside one request (proxy timeouts). (Parts went one at a time, slower
   than the old single PUT; item 7 pipelines them.)
7. **Quotas, usage, health and role tests. — Done.** Usage per folder (size and files on storage; versions and trash;
   deduplicated data and snapshots of standard-encryption Backup folders), summed per person and back-end, counted by a
   background scan and kept current between scans by counting accepted uploads; quotas per person and per user of a
   shared back-end, enforced in the gateway (507, a failed sync, QuotaWarning/OverQuota alerts) without ever blocking
   deletes, prunes, restores or reads; periodic connection tests of every back-end with StorageFailing alerts and
   recovery; API-level tests (`src/ASync.Tests/Api`, the real server on PostgreSQL) that walk the routing table and
   check role separation and ownership on every endpoint, which found two endpoints that did not check the folder
   (lease renew and release) and one that validated before checking ownership (device rename). Part uploads are
   pipelined again (3 parts in flight). See "Storage usage, quotas and health" and "Large files". Left open: deletions
   count only after the next scan (usage errs high); a modified agent could use a prune claim to write past its
   quota; no per-folder quota; no quota on the server's own temp space; parallel uploads of several files.

The gap list is complete; M3 (desktop app) has started.

Open questions:
- Should there be a SQLite option for small installs?
- Apple and Google developer accounts, relay domain.
- Product name: "ASync" is hard to search for.

## Implementation notes (gotchas)

- **`FolderBackendCache` is keyed by folder id**, and a folder being created has id 0. Code that runs before
  the folder is saved (creating its repository) must use `OpenDedicatedAsync`, or the second new folder gets
  the first one's directory.
- **Columns with a database default and 0 as a real value** (`PruneIntervalDays`…) need `HasSentinel(-1)`, or
  EF leaves 0 out of the INSERT and the database stores the default.
- **Central packages:** `Directory.Packages.props` uses transitive pinning. Without it, Npgsql's EF Core
  Relational dependency conflicts with EF Core 10.0.14 (MSB3277).
- **Hashing:** `Codes.HashCode` normalizes (uppercase, no separators) and is for human-typed codes.
  `Codes.HashSecret` is exact and is for refresh tokens and device codes. Do not mix them.
- **Tests:** `JwtKeyService.InitializeAsync` with `Jwt:SigningKey` configured never touches the database, so
  tests pass `null!` for the context.
- **Enums** serialize as strings in controllers and in SignalR (`JsonStringEnumConverter` is registered for
  both in `ServiceRegistration.cs`); keep the two in step.
- **Storage settings JSON:** each derived record's `Type` override needs its own `[JsonIgnore]`, or it
  clashes with the `type` discriminator. Controllers set `AllowOutOfOrderMetadataProperties`.
- **Engine JSON** goes through the source-generated `EngineJson` context, so it works with trimming and AOT
  on iOS.
- **SMB** always uses port 445 (SMBLibrary has no port option). The test Samba is reached on its container
  IP.
- **Webhook bodies are buffered** (`ByteArrayContent`, not `JsonContent`): `JsonContent` streams with chunked
  transfer encoding, which some receivers (and the e2e test's tiny listener) do not read.
- **Two `Program` types in the tests:** `ASync.Tests` references both the server and `async-cli`, so the server's
  project reference has `Aliases="global,server"` and the API tests use `WebApplicationFactory<server::Program>`.
- **Usage upserts** (`UsageRepository`) are raw SQL (`INSERT … ON CONFLICT DO UPDATE`) on purpose: pending bytes are
  added by concurrent gateway requests, and an EF read-modify-write would lose some.
- **SPA:** `vite build` writes to `src/ASync.Api/wwwroot` (gitignored). The Docker image builds the UI
  itself.
- **iOS project files:** XML comments in `ASync.App.iOS.csproj` must not contain `--` (MSBuild refuses the project: found
  in task 22's first Mac run, so write "the signed mode of package-ios.sh", not the option); the plists take no comments at all.
- **PhotoKit (task 23):** registering a `PHPhotoLibraryChangeObserver` (or fetching) before the person answered makes iOS ask for the
  photo permission: register only once access is granted. `modificationDate` moves with favourites and album changes: never use it
  as an original's time in the tree. A `requestData` error arrives at the end of the pieces, after `OpenRead` returned: whatever
  watches for "not available now" must watch the stream (`MediaTree.WatchedStream`). Pass NSNumbers to `NSPredicate` as `%@`.
  `PHAssetResource.uniformTypeIdentifier` is obsolete on iOS 26 (use `contentType` there; the analyzer flags it). **Simulator
  permission:** on iOS 26 PhotoKit asks TCC for `kTCCServicePhotos` with auth version 2, while `xcrun simctl privacy grant photos`
  writes a version-1 row: the app then reads "not determined" (tccd's log: `authValue=1, authVersion=2`). The smoke test writes the
  row into the simulator's `TCC.db` with `auth_version` 2 while it is shut down (`auth_value` 2 full, 3 limited).
- **Contacts and EventKit (task 24):** never fetch `CNContactNoteKey` (it throws without Apple's notes entitlement). Fetch per
  container with `unifyResults = false`, or a contact linked across accounts comes back as one unified card in the wrong container.
  EventKit lists occurrences, not series, at most four years per predicate, and never says which occurrences were deleted: the
  series and its EXDATEs are rebuilt (`IosEventMapping.Events`); `eventIdentifier` changes with syncs, the external identifier is the
  UID — except that a moved occurrence of a local calendar's series gets an identifier and a UID of its own (match it by its
  `occurrenceDate`). `CNLabelPhoneNumberAppleWatch` is the plain "Apple Watch", not `_$!<…>!$_`. An open permission question
  survives the app's relaunch on the simulator: restart the simulator before showing another. An all-day event's `endDate` is the last second of its last day. `EKEventStoreChanged` and `CNContactStoreDidChange` are
  posted for the app's own saves too (a restore triggers a backup that finds nothing new). An event store made before the
  permission was granted may not see the calendars: it is made again after the answer.
- **iOS File Provider (task 25):** `AllowsEvicting` and several FileProvider types are macOS or iOS 16+ only, and the iOS
  reference assembly implies Mac Catalyst for the platform analyzer: the extension says `[assembly: UnsupportedOSPlatform("maccatalyst")]`,
  the app guards with `FileProviderDomains.Replicated` (a `SupportedOSPlatformGuard`); a guard inside a lambda does not count, so the
  callbacks live in annotated methods. CI's SDK found a CA1416 a local `check-ios.sh` (SDK 10.0.115) did not: CI's check job is
  the authority. The app group changes where the store is: never hard-code `Library/Application Support/async` of the app's
  container (ask `IosAgent.ConfigDirectory`, or `fp-state` in the smoke test). On the simulator: the pinned SDK does not embed app
  extensions by itself (`_AsyncEmbedFileProvider` does), a new domain is off until enabled (the testing mode keeps the smoke test's
  on), and read-only (locked) items cannot be created in the replica: see "Found on the way" in "iOS File Provider (task 25)".
- **iOS app delegate methods** that Avalonia's `AvaloniaAppDelegate` lacks are added with `[Export]` in our subclass
  (`willFinishLaunching`, the remote-notification callbacks); scene-delegate methods cannot be added that way (Avalonia's scene
  delegate is internal and sealed): the quick action's is added to its Objective-C class at launch (`QuickActions`).
