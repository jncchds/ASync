# Open layout (tasks D1, D2)

Status: **approved** by the user on 2026-12-08 (one copy of history; Mirror/TwoWay keep versions and trash; new folders default to no encryption; devices of a Backup folder share one tree). AGENTS.md links here; this file is the reference for the format.

Implementation: task D1 built the engine (sections 1–6), device backup runs and Mirror/TwoWay on encrypted trees, server
set-up, browsing, maintenance and purges, and the choice of encryption in the web UI and the app. Task D2 added Photos,
Contacts and Calendars in the open layout with templates (section 7), conversion jobs (section 9), adoption by a gateway
hash (section 10) and end-to-end encryption for Mirror and TwoWay. The "As built" notes say where the code differs from
the plan. See AGENTS.md "Open layout".

The goal, in the user's words: *"an easy conversion between an existing backup via Nextcloud or similar and ASync."*
A folder on storage is an ordinary tree that Nextcloud, an SMB share or a bucket shows as it is. ASync keeps its
history in `.async/` beside it. An existing tree can be adopted without uploading it again, and someone who leaves
ASync keeps usable files.

## 1. Storage layout

One layout for Backup, Mirror and TwoWay. Every new folder uses it. The repository layout (M1) stays readable so
that old folders keep working and can be converted (section 9).

```
<the tree>                     the live tree: the folder as it is
.async/layout.json             plaintext: the format marker (below)
.async/history/                the history store: a repository, format v2 (section 3): config, keys/, data/, index/, snapshots/, locks/, pending/, contents/
.async/names/<siv>             encrypted folders: the full encrypted form of a name too long for the storage (section 2)
.async/versions/<path>~<stamp> Mirror/TwoWay: an earlier version of a file (as today's plain layout)
                               (<path>/~<stamp> when the name is over 230 bytes)
.async/trash/<stamp>/<path>    Mirror/TwoWay: a deleted file (as today)
.async/incoming/<key>          uploads in progress, moved into place when complete (as today)
.async/media/<path>.json       Photos folders: the sidecar of the asset stored at <path> (section 7)
.async/convert.json            only while a conversion job runs: its progress (section 9)
```

`layout.json`:
```json
{ "format": "async-open", "version": 1, "id": "<32 hex>", "encryption": "none" | "encrypted", "created": "…" }
```
- It is never encrypted: a reader must learn from it whether names are encrypted.
- `encryption` says only whether the tree is encrypted. Who holds the key (the server or the person) is told by the
  key files in `.async/history/keys/`, as today.
- A directory with `.async/layout.json` is an open-layout folder. A directory with `config` at its root is a
  repository folder. A directory with neither is a plain tree that can be adopted (section 10).

**Today's plain layout is already this layout with `encryption: none` and no history store.** Existing Mirror and
TwoWay folders need no conversion: their first run under the new code writes `layout.json`.

## 2. Encryption

Three options per folder, chosen at creation (and changed later only by a conversion job, section 9):

| Option | `Folder.Encryption` | Live tree | Key files in `.async/history/keys/` |
|---|---|---|---|
| None (new) | `None` | plain names and contents | one `Open` key file (below) |
| Server key (today's Transport) | `Transport` | encrypted | `Server` + `Recovery` |
| End-to-end (today's EndToEnd) | `EndToEnd` | encrypted | `Passphrase` + `Recovery` |

**One set of keys per folder.** The history store's `RepositoryKeys` (encryption key, id key) are the folder's keys.
The live tree uses subkeys derived from them with HKDF-SHA256 (info strings `async-open-name-mac`,
`async-open-name-enc`, `async-open-content`, `async-open-salt`). Key wrapping, passphrase changes, recovery keys,
the server key under Data Protection and taking a folder over all work as today, on the history store's key files.

**Unencrypted folders** still have a history store, because the store's code is the repository's, which always
encrypts. Its keys are kept in an `Open` key file: wrapped by a fixed, published all-zero key, so anyone with the
storage opens it without a secret (`async-cli restore --repo …/.async/history` asks for none). That reuses every
line of the repository code. It is honest: the history of an unencrypted folder is as readable as its live tree.

**Names** (every path segment of the live tree, and the segments after the fixed directory under
`.async/versions|trash|incoming|media`): deterministic, so a path can be looked up without listing.
- `siv = HMAC-SHA256(Kmac, utf8(name))[0..16]`; `ct = AES-256-CTR(Kenc, iv = siv, utf8(name))`;
  stored name = lowercase Base32 (RFC 4648, no padding) of `siv ‖ ct`. Decryption recomputes the HMAC and
  compares, so a name is authenticated. (This is SIV built from BCL primitives; AES-SIV itself is not in the BCL.)
- No directory context: the same name encrypts the same way in every directory, so renaming a directory is one
  move. It reveals which names are equal; the user accepted that the tree's shape is visible.
- Base32 because SMB, Windows, macOS and many Nextcloud servers are case-insensitive. A stored name has
  `1.6 × (16 + n)` characters, so names up to 143 bytes fit the usual 255-character limit. A longer name is stored
  as `~<Base32 of siv>` and its full encrypted form goes in `.async/names/<Base32 of siv>`.
- A name in an encrypted tree that does not decrypt (a file Nextcloud put there) is foreign: it is left alone,
  never synced, and `check` lists it.

**Contents** (each live file on its own, so ranged reads work):
```
"AOF1" (4) | salt (16) | block 0 | block 1 | … | block n-1
block i = AES-256-GCM(key, nonce = i as 12 bytes big-endian, ad = i as 8 bytes ‖ last-flag, 64 KiB of plaintext) | tag (16)
key = HKDF(Kcontent, salt);  salt = HMAC-SHA256(Ksalt, file id)[0..16]   (file id: section 3)
```
- 64 KiB blocks: 0.025 % overhead, a ranged read fetches at most one extra block at each end.
- An empty file is the header plus one empty final block, so truncation is always detected (the last flag).
- The salt is derived from the content: the same content gives the same ciphertext. Interrupted uploads continue
  with identical parts (the gateway's resumable uploads need that), and a key and nonce pair is never used for two
  different plaintexts. It costs one extra read of each uploaded file to hash it first. It reveals which files are
  equal, which the shape of the tree already nearly does.
- The plaintext size follows from the stored size, so listings show real sizes without reading anything.

**Implementation:** `EncryptedTreeBackend : IStorageBackend`, a decorator that encrypts and decrypts paths and
contents and passes `.async/layout.json` and `.async/history/**` through. `PlainStore`, `FolderSyncer`,
`PlainBrowser` and `PlainFileService` work on encrypted folders without change, on top of it. End-to-end folders
wrap the device's `RemoteStorageBackend`; server-key folders wrap it on the device too (the server key is fetched as
today), and the server wraps its own back-end for browsing.

## 3. The history store

`.async/history/` is a repository (`Repository`, opened through a `PrefixedBackend`): chunking (FastCDC), packs, the
index, compression, key files, locks, forget, prune and check are today's code. It is format **version 2**, which
adds two things to version 1 (v1 repositories stay readable, unchanged):

```
.async/history/pending/<xx>/<file id>   a whole earlier file, moved here when ASync replaced or deleted it
.async/history/contents/<id>            encrypted: file id → content blobs, for files folded into packs
```

**Decision (the user, 2026-12-08): one copy.** The history store holds content only once it has left the live tree.
A snapshot refers to an unchanged file by its **file id**, and its bytes stay in the live file until ASync replaces
or deletes that file.

- **File id** = HMAC-SHA256(id key, the whole plaintext), in hex. Keyed, so the storage learns nothing from it; for
  an unencrypted folder the key is public anyway.
- **When ASync replaces or deletes a live file** that a snapshot refers to (its size and mtime match a snapshot node
  with that path), the file is first **moved** to `pending/<xx>/<file id>` (a rename on the storage: nothing is
  downloaded or uploaded; in an encrypted folder the ciphertext moves as it is). If that pending file or a content
  entry already exists, the live file is deleted instead (whole-file deduplication at once).
- **Folding** (part of prune): each pending file is read, chunked into packs (chunk-level deduplication against
  everything stored), recorded in a `contents/` file, and then deleted. The server folds for None and server-key
  folders; for end-to-end folders the device that runs the prune does, downloading the pending files.
- **The accepted risk:** a live file overwritten or deleted **outside ASync** (Nextcloud, the SMB share) takes the
  versions that only lived in it with it. `check` reports such snapshot entries as lost; a restore skips them with
  an error per file.

Space for a 200 GB photo library: 200 GB plus replaced and deleted files (photos rarely change). Upload per changed
file: the file only. An end-to-end device pays for old content only when it prunes.

## 4. Snapshots

A snapshot is today's `Snapshot` record with today's `Tree` objects. A file node may now carry `Hash` (the file id)
instead of `Content`:
- `Content` (blob ids): the bytes are in the history store's packs (every v1 snapshot, and converted ones).
- `Hash`: look it up in `contents/` (packs), else in `pending/`, else it is the live file at the node's path when
  that file's size and mtime still match; otherwise the version is lost. Reads verify the file id at the end.

- **What is snapshotted:** the live tree on the storage, not the device's folder. Files that appeared on the
  storage side (put there by Nextcloud) are in the next snapshot.
- **How:** `SnapshotRunner` walks `LiveTree : ILocalTree` (the decrypted live tree) like `BackupRunner`: a file whose
  size and mtime equal the parent snapshot's node keeps that node unread; a changed or new file is read once to
  compute its file id, from the device's own copy when the sync just uploaded it, otherwise from the storage.
  Nothing is chunked or uploaded to make a snapshot; only its tree objects are written.
- `Source` = `folder` for every snapshot of an open-layout folder (one tree), with the `DeviceId` and `Hostname` of the
  device that made it. Snapshots converted from a repository keep their device sources.
- Browsing, the ZIP and file downloads, offline restore and Photos/Contacts restore read snapshots through one
  `HistoryReader.OpenFileAsync(node, path)` that does the lookup above.

## 5. A run in each mode

All three start by syncing the live tree with `FolderSyncer` (over `EncryptedTreeBackend` when encrypted).

- **Backup** (device → storage):
  1. Upload new and changed files; delete from the storage what this device uploaded earlier and has deleted
     since. Files the device never uploaded (put there by someone else) are left alone. That is Mirror Upload with
     one difference in `Decide`: a remote file without a base entry is kept, not deleted.
  2. Replaced and deleted files go to `pending/` when a snapshot refers to them (section 3), not to
     `.async/versions` or the trash.
  3. Snapshot (section 4), skipped when nothing changed (as today), then forget per the retention policy.
  - **Several devices** share the one tree (the user's decision): a path written by two devices is last writer
    wins, and the history keeps the earlier content.
- **Mirror, TwoWay** (the user's decision): as today, with versions and trash in `.async/` as whole files, now also
  for encrypted folders. No snapshots.

## 6. Retention, prune and check

- **Forget** per `RetentionPolicy`, per source, as today.
- **Prune** (`RepositoryMaintenance`, extended for v2): folds pending files into packs; the used set adds the
  blobs of every `contents/` entry a snapshot refers to; `contents/` entries and pending files no snapshot refers to
  are dropped (the same crash-safe order: new packs, new index and contents files, then deletions). The server runs
  it for None and server-key folders, a device for end-to-end ones (the existing claim protocol).
- **Check:** as today, plus every `Hash` node must resolve (contents, pending, or a live file with the same size and
  mtime; `--read-data` also hashes a sample). Lost versions are errors. In encrypted folders, live names that do not
  decrypt are listed as warnings.
- **Mirror/TwoWay versions and trash:** `PlainStore.CleanUpAsync` as today.

## 7. Phone media: the layout template

A Photos folder has a **template** (`Folder.PathTemplate`) that says where each asset goes in the live tree.
Default `{yyyy}/{MM}/{name}`; for a Nextcloud instant-upload folder, for example
`InstantUpload/Camera/{yyyy}/{MM}/{name}`.

| Token | Value |
|---|---|
| `{name}` | the original file name (made safe as `MediaLayout` does today) |
| `{stem}`, `{ext}` | the name without its extension, the extension (lower case, no dot) |
| `{yyyy}` `{yy}` `{MM}` `{dd}` | date taken, else modified, UTC |
| `{type}` | `Photos` or `Videos` |
| `{album}` | the first album's name (`Unsorted` when none) |
| `{device}` | the device's name |

- Must end with `{name}` or `{stem}`; `..`, leading `/` and `.async` are refused.
- **Clashes:** when the path is taken by another asset (another phone, or a file already there), the asset gets
  `IMG_0001 (2).jpg`, then `(3)`. The path an asset got is kept in the device's sync state, so it never moves.
- **Sidecars** (today's sidecar format 1, unchanged) go to `.async/media/<path>.json`, not beside the photo, so the
  tree is what a gallery or Nextcloud expects. Further resources of an asset (iOS live, edited, raw) keep today's
  `.<role>` suffix beside the original.
- Contacts and calendars: one file per collection, `{collection}.vcf` / `{collection}.ics` at the root (today's
  `CollectionLayout` names); no template.

**As built (D2):**
- `OpenMedia.PlaceAsync` places assets oldest first (date, then id), so clashes resolve the same way on every run. A
  file already at the path with the same size and time, or the same SHA-256 as the asset's original, is adopted
  instead of getting a suffix. The device's `media.json` keeps each asset's path and its sidecar's hash.
- Sidecars are written after the sync (`OpenMedia.WriteSidecarsAsync`): a changed one is preserved into the history
  store first, and the sidecar of an asset that left the selection is deleted. They name the placed files, and they
  are snapshotted with the tree (`OpenFolder.IsSnapshotted`: the live tree plus `.async/media/`).
- The template can be edited later (web form under *Advanced*, the app's add-folder view); assets already placed keep
  their path.
- Contacts and calendars keep today's tree: a directory per account or calendar with `account.json`. Their generated
  files are uploaded when their hash changes (`BaseEntry.Hash`), since a regenerated file may keep its size and time.
- `MediaRestorer` and `CollectionRestorer` read through `Repository.OpenFileAsync`; for open-layout snapshots
  (`Source == "folder"`) sidecars come from `.async/media/`.

## 8. Data model

- `Folder.Encryption`: new value `None`. Migration: Mirror and TwoWay folders become `None` (that is what they are on
  storage); Backup folders keep theirs.
- `Folder.Layout`: `Repository` | `Open` (new). Migration: Backup folders `Repository`, Mirror/TwoWay `Open`. New
  folders `Open`.
- `Folder.PathTemplate` (string, Photos only, null = default).
- `Folder.Conversion` (jsonb, null when none): the running or last conversion job, its kind, progress, message and
  who runs it (`server` or a device id).
- `Folder.ProtectedRepositoryKey` and `RecoveryKeyCreatedAt` now apply to every server-key folder, any mode.
- Contracts: the same fields in `FolderDto`, `SaveFolderRequest`, `DeviceFolderDto`.

## 9. Conversion jobs

Each runs where the key is: on the server for None and server-key folders, on a device (or `async-cli convert`)
for end-to-end ones. Each is resumable: it records progress in `.async/convert.json` and the folder row, and starts
again where it stopped.

- **Repository → open** (per folder, optional):
  1. Move the repository's `config`, `keys/`, `data/`, `index/` and `snapshots/` into `.async/history/` (moves, not
     copies, except on S3, where a move is copy + delete). Every snapshot and its history come along as they are:
     nothing is replayed or re-chunked.
  2. Write the chosen snapshot (default: the newest; any source) into the live tree, encrypted if the folder stays
     encrypted. Further runs work on the open layout.
  - "Replay oldest to newest" is unnecessary: the snapshots are already in the history store.

**As built (D2):** `OpenLayoutConverter` with a state file `.async/convert.json` (`Kind`, `Encrypted`, `Snapshot`,
`Started`, `Moved`):
- Repository → open copies the key files first, moves `data/`, `index/` and `snapshots/`, and `config` last; leftover
  root key files and locks are removed only until the move is recorded. A resumed job breaks the history's locks (the
  interrupted job held them). The live tree is written file by file, skipping files that already match; then
  `layout.json` and the state file goes. An encrypted repository may also become `None` here (an Open key file
  replaces the others).
- Encrypted ↔ none adds the new key files first, packs `pending/` (a prune) so only the live tree and `.async/` files
  need rewriting, rewrites every file under its new name (a name that decrypts tells done from to-do), drops
  `.async/names` when decrypting, removes emptied directories, then writes `layout.json` and the final key files.
- **Not built:** the offer to start a new history store when going from none to encrypted; the web dialog warns
  instead. Server key ↔ end-to-end is refused: convert to none first.
- The server's part: `ConversionService` (start, run, device reports), `ConversionWorker` (one job at a time, every
  minute and when signalled, continues after a restart), `POST api/folders/{id}/convert`,
  `PUT api/sync/folders/{id}/conversion`, `async-cli convert` (`DeviceConversion`). While a job runs devices see the
  folder as paused (instead of a 409 per run) and the server skips its prune and check. A Mirror or TwoWay folder of an
  earlier version without `layout.json` is adopted as unencrypted first.
- **Encrypted ↔ none, in place:** each live file is read, decrypted (or encrypted) and written under its new name,
  then the old one is deleted. A name that decrypts is still to do (to none) or done (to encrypted), so resuming
  needs no list. Then the key files change: to none, an `Open` key file is added and the others are deleted; to
  encrypted, the reverse. **Going from none to encrypted keeps the history's keys**, which anyone could read while
  the folder was unencrypted: the job says so and offers to start a new history store instead.
- Devices pause the folder while a job runs (the server answers 409 to their runs, as for a lease).

## 10. Adopting an existing tree

Creating a folder on a path that holds a plain tree (a Nextcloud folder) adopts it:
- The server writes `layout.json` and creates the history store. Nothing else on the storage changes.
- A device's first run lists the tree. A device file with the same path and size, and the same mtime or (when the
  mtime differs) the same SHA-256, is recorded as synced without an upload. TwoWay already does this
  (`Action.Compare`); Backup and Mirror Upload get the same rule. The hash of a storage file comes from a new gateway
  call (`GET storage/hash?path=`), so the server reads it, not the device.
- The first snapshot reads the device's copy for matching files, the storage for the rest.
- Encrypted folders cannot adopt a plain tree directly: adopt it unencrypted, then convert (section 9).

**As built (D2):** the gateway answers `GET storage/hash?path=` with `{ sha256 }` for the folder's devices only. On the
device, `RemoteStorageBackend` implements `IContentHashing`, which `FolderSyncer` uses to compare when it can (other
back-ends read the file). Mirror Upload adopts a first-seen file of the same size the way Backup does: the same time,
or else the same content, is recorded as synced; a different one is uploaded. TwoWay compares the same way and makes a
conflict copy when the contents differ.

## 11. What changes where

- **Engine:** `Open/` — `OpenLayout` (layout.json, open and create), `NameCipher`, `ContentCipher`,
  `EncryptedTreeBackend`, `LiveTree`, `OpenLayoutConverter`; `KeyKind.Open`; `PathTemplate`. Conformance tests run
  `EncryptedTreeBackend` over Local and the remote back-ends.
- **Client:** `BackupJob` on open-layout folders (sync + snapshot), `FolderSyncer`'s Backup rule and adoption,
  `MediaTree` with the template, `RepositoryAccess` for the history store, `async-cli convert`.
- **Server:** `FolderService` (create with `None`, the layout and the template; adoption), the snapshot browser and
  maintenance on `.async/history`, the plain file browser on encrypted trees, the conversion jobs, the hash call, a
  migration via `dotnet ef`.
- **Web UI:** the folder form (encryption None / Server key / End-to-end, the template for Photos, a note on
  adopting), *Convert…* on the folder card, *Snapshots* for every Backup folder with a server-readable key.
- **Apps:** the same choices when a device adds a folder; nothing new in normal use.

## 12. Order of implementation

1. Engine: ciphers, `EncryptedTreeBackend`, `OpenLayout`, `LiveTree`, the `Open` key kind; conformance and
   round-trip tests.
2. Backup on the open layout (sync + snapshot + forget), Mirror/TwoWay over encrypted trees; adoption.
3. Server: model + migration, creation, browsing and maintenance on open folders.
4. Phone media templates.
5. Conversion jobs (server, device, CLI).
6. Web UI and app.
7. Docs, `scripts/e2e-sync.sh`, the runtime checks.
