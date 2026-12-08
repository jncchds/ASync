# Task D1 report: open-layout folders (design and first implementation)

Branch `task/d01-open-layout` (from `cleanup`), pushed. The task was too large for one session. It stops at a clean,
tested and pushed step. What is left is listed below for D2.

Commits:
- `3894f8d` docs(design): `docs/design/open-layout.md`, approved by the user on 2026-12-08 (decisions below)
- `c5e533f` engine: encrypted live trees, history store v2 with file-id snapshots, preserve, fold and check
- `9bcf289` client backup runs on the open layout; server model, migration, set-up, browsing, maintenance, purges
- `32c6275` document catalog (Files app / DocumentsProvider) on encrypted trees and unpacked snapshot files;
  Photos/Contacts/Calendars keep the repository layout for now
- `1d92877` web UI and app: choice of None / server key / end-to-end; CLI offline `--repo` on open folders; docs; e2e section
- `91194a3` API test fixtures; e2e copy retry and whole-folder size
- this report

## User decisions (in the design doc)
- History has **one copy**: a replaced or deleted file is moved into `.async/history/pending/` by a storage rename, and a
  prune packs it. A file changed outside ASync loses its older versions, and `check` reports them as lost.
- Mirror/TwoWay keep `.async/versions` and `.async/trash` and take no snapshots.
- New folders default to **no encryption**.
- All devices of a Backup folder share **one tree**: the last writer wins, and a device deletes only what it uploaded.

## What works
- **Engine** (`src/ASync.Engine/Open`, `Repository/History.cs`):
  - Folder tree: `layout.json` marks the folder. Encrypted folders use SIV-encrypted names (with `.async/names` for long
    ones) and AES-GCM block contents.
  - History store, repository format v2: snapshots point at files by file id while the bytes are still in the live
    tree; `pending/` holds replaced and deleted files; `contents/` maps file ids to blobs.
  - `OpenFileAsync` reads a file from its packs, `pending/` or the live tree. A live file is taken when its size
    matches, then checked against the file id (a storage copy loses modification times).
  - Prune folds `pending/` into packs. Check reports lost content.
  - An Open key file lets an unencrypted folder's history open without a secret.
  - Conformance tests run on Local, S3, WebDAV, SFTP and SMB through the encrypting layer.
- **Devices:** `OpenBackupJob` runs `FolderSyncer` in Backup mode, then `SnapshotRunner`.
  - Backup mode uploads changes and keeps files added on the storage.
  - Same size plus same time, or the same content, counts as "already there": the file is adopted without uploading.
  - Mirror/TwoWay folders on encrypted trees go through `EncryptedTreeBackend`.
- **Server:**
  - `Folder.Layout` and `Folder.PathTemplate`, added by migration `OpenLayout`. The migration turns existing Mirror/TwoWay
    folders into None/Open. They were already plain on the storage, and "Transport" only meant TLS for them. Backup
    folders stay Repository.
  - `BackupRepositoryService.SetUpAsync` sets up new None and Transport folders. An unencrypted directory is adopted as
    it is. An earlier version's repository found in the directory is taken over in the repository layout.
  - Snapshots, prune/check, usage, recovery keys and purge locks all work on `.async/history`.
  - The server also maintains None Backup folders.
  - The file browser decrypts encrypted trees.
  - End-to-end is still Backup-only on the server. E2E Mirror/TwoWay has no device set-up path yet.
- **UI:** the web folder form offers None (the default), *Encrypted with the server's key* and, for Backup, *End-to-end*.
  The pills show the encryption. The server browses every folder that is not end-to-end. The app has an *Encrypt on the
  storage* box. Screenshots were sent to the user.
- **CLI:** `snapshots/restore --repo` recognise open folders. An unencrypted folder needs no key.
- **Docs:** AGENTS.md has a new "Open layout" section, plus updated decisions, data model and layout headings. README,
  RELEASE_NOTES (v0.1.10, dated 2026-12-08, one bullet) and the design doc's status are updated.

## Checks
- `dotnet build ASync.slnx`: 0 warnings.
- ASync.Tests: 831 passed with the async-test containers (remote back-ends and PostgreSQL API tests), 0 failed.
- ASync.App.Tests: 377 passed.
- `tsc` and `eslint` are clean.
- `scripts/check-ios.sh` is OK.
- The async-test containers were brought down afterwards (`down -v`).
- `scripts/e2e-sync.sh` (NO_DOCKER_AGENT=1) has a new **open layout** section, which passes:
  - Unencrypted Backup: the file is plain on the storage, the history is in `.async/history`, and a file added on the
    storage is kept and is in the next snapshot.
  - Older versions restore. Web snapshots list. An offline `--repo` works without a key.
  - Encrypted two-way: no plain names or content on the storage, A → B sync works, and the web file list shows the
    real names.
  - Final run: 338 checks passed. Only the 2 checks that were already failing fail (below).
  - To avoid a race, the scenario now waits for the server's first prune/check of a new folder before it copies the
    folder's directory, and it retries `docker cp`. Copying while the server ran maintenance took its lock along.
- **Two e2e checks were already failing before this task.** Both come from earlier cleanup tasks, and I left them alone:
  - "the web UI lists it, 'added from' B": `addedFromDevice` no longer exists in the code.
  - "the admin sets a 512 KB quota": the response now nests `quotaBytes` under `quota`.

## Left for D2
1. **Photos, Contacts and Calendars in the open layout** (design section 7).
   - `Folder.PathTemplate` is stored and validated. `Contracts/PathTemplates` renders the tokens and clash suffixes.
   - Still needed: `MediaTree`/`MediaLayout` rendering through the template, sidecars in `.async/media`, and
     `MediaRestorer`/`CollectionRestorer` reading through `OpenFileAsync(node, path)`.
   - Then switch `FolderService` from `Repository` to `Open` for those kinds, and add a template field to the forms.
2. **Conversion jobs** (section 9): repository → open, and encrypted ↔ plain. This also needs a *Convert…* entry in the
   web UI.
3. **Adoption by hash** (section 10): a gateway `GET storage/hash`, so a file with a different time is compared without
   downloading it. Also the Mirror Upload adoption rule.
4. **End-to-end for Mirror/TwoWay** (server rule, device set-up and unlock), if wanted.
5. `OpenFolder.PreserveAsync` keeps a version only when the live file still has the snapshot's modification time. After
   a storage copy that loses times, the first replacement is not preserved. This could compare by file id instead.
6. Fix the two stale e2e checks above.
