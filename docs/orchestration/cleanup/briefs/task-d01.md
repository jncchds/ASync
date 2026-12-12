Task D1 (open-layout backups: design **and implementation**) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

**Two exceptions to common.md for this task:**
- This is a feature task, not a cleanup.
- It **may add a new storage format**. The user asked for it, and the old repository format stays readable for conversion.

**Setup:**
- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-d01`
- **Branch:** `task/d01-open-layout`, based on the local `cleanup` branch.
- **Read:**
  - `docs/orchestration/cleanup/notes/open-layout-backups.md`: the user's requirements and answers. These are binding.
  - In AGENTS.md:
    - "Repository layout";
    - "Plain layout";
    - "Sync", "Backup", "Mirror and TwoWay", "Large files";
    - "Recovery of Transport folders";
    - "Photos and videos" and the contacts/calendars section;
    - "Data model";
    - "Implementation notes".
  - The code:
    - `src/ASync.Engine` (Repository, Plain/PlainStore, Backup, Maintenance, Crypto, Storage);
    - `src/ASync.Client.Core` (Sync/FolderSyncer, Sync/BackupJob, Media/*, SyncAgent);
    - the server's snapshot and plain-file services.

## The user's goal
> "I wanted an easy conversion between an existing backup via Nextcloud or similar and ASync."

A folder on storage should be an ordinary tree that Nextcloud, an SMB share or a bucket shows as it is. ASync adds history and snapshots in a `.async/` folder. You can adopt an existing tree without re-uploading it. You can leave ASync and keep usable files.

The user also said: **"D1 must implement the idea in a logical way"** and **"let D1 implement rather than just design"**.

## Binding decisions (from the user)
1. **One layout for every mode** (Backup, Mirror, TwoWay). New folders use only this layout. The repository format is kept only so old folders keep working and can be converted.
2. **The live tree is the folder as it is.**
   - Plain: real names and real contents.
   - Encrypted: each file's contents encrypted on its own (in authenticated blocks, so ranged reads still work), and each file and folder **name** encrypted.
   - The meta folder `.async` keeps its plain name; everything inside it is encrypted when the folder is.
   - Encrypted folders reveal the tree's shape, the file count, approximate sizes and change times. The user accepts that.
3. **Encryption options:** none (new), server-held key (today's Transport), and end-to-end (today's EndToEnd: passphrase and recovery key). Key wrapping works as today (`KeyFile`, recovery keys, server key via Data Protection).
4. **Deduplication.**
   - The plain live tree is a straight copy and needs none.
   - Versions and snapshots **must** be deduplicated.
   - Encrypted content should be deduplicated "somehow". Use a content-addressed history store under `.async/`, reusing the repository's chunking, packs and index, so identical content is stored once across versions and snapshots.
5. **Whole-folder snapshots stay.** That means browsing, restoring the folder as of a date, retention (forget and prune) and check. A snapshot lists every path with its size, mtime and content id, and says where the bytes are (the live file, or blobs in the history store).
6. **Files that appear on the storage side** (put there by Nextcloud or similar) **become part of the next snapshot.**
7. **Phone media** (photos/videos, also contacts/calendars where it applies) use a **per-folder layout template** you can configure, for example `{type}/{yyyy}/{MM}`. That lets a phone back up into an existing Nextcloud scheme, such as an instant-upload folder. Name clashes get a suffix, and media sidecars live under `.async/`.
8. **Conversion.**
   - Convert an existing repository-format folder into this layout. This is optional and chosen per folder. It replays the snapshots oldest to newest so the history comes along; a "latest only" choice is fine as an option.
   - Turn an encrypted folder into a plain one, and the reverse, in place, as a resumable job.
   - Jobs that need the key run on the server for server-key folders, and on a device or `async-cli` for end-to-end folders.
9. **Adopting an existing tree:** create a folder on an existing path. The first run indexes what is there. Device files that match by path and size, and by mtime or hash, are not uploaded again.

## How to work: design first, then implement in logical steps
1. **Design doc.** Write `docs/design/open-layout.md` (AGENTS.md links to it). Keep it short and concrete:
   - the storage layout and the meaning of each file under `.async/`;
   - the name and content encryption scheme (algorithms, deterministic names, block size), and how keys are wrapped;
   - how the history store reuses the repository code;
   - the snapshot format;
   - how a run works for Backup, Mirror and TwoWay;
   - retention, prune and check;
   - the layout template syntax;
   - conversion and adoption;
   - the data-model changes;
   - what the server, web UI, apps and CLI change.

   Settle the main open choice: does the history store hold a copy of current content at every backup ("two copies", simple and never needs the old bytes back), or only when a file is replaced or deleted? The second costs less space, but end-to-end devices then have to fetch old content first. Recommend one, with numbers.

   Send the user the doc's key decisions in one short message (SendUserFile for the doc, or a summary), with **at most 4 questions**, and wait for the answers. Commit the approved doc.
2. **Implement in the order the design gives.** Each step should be mergeable and tested. A likely order:
   1. the engine store (live tree, plain and encrypted, `.async` history store, snapshots, retention, prune, check), with conformance tests on `LocalBackend` and the remote back-ends;
   2. sync and backup on it, for all three modes;
   3. the server (folder creation with the new options and template; snapshot and file browsing, downloads and maintenance over the new store; migration only through `dotnet ef`);
   4. phone media templates;
   5. conversion and adoption jobs;
   6. the web UI folder form, the conversion action and the app;
   7. docs and an end-to-end check.

   Old folders must keep working throughout.
3. **If the task is too large for one session,** stop at a clean, tested, pushed step. Write the report with exactly what is done and what is left, and report. The orchestrator then starts D2 with the rest. That is better than a half-finished step.

## Tests
- Engine:
  - round trips (plain and encrypted);
  - name encryption is deterministic and reversible;
  - dedup across versions and snapshots;
  - storage-side files show up in the next snapshot;
  - retention, prune and check;
  - template rendering and clashes;
  - conversion and adoption.
- `dotnet test` for both test projects, plus the remote back-end and PostgreSQL tests with the `async-test` containers.
- `scripts/e2e-sync.sh` extended with a plain open-layout folder and an encrypted one.

## Runtime check
- In Docker:
  - create a plain Backup folder on a WebDAV or local back-end, run a backup, and confirm that the stored tree looks like the source;
  - make a snapshot, change and delete a file, then restore as of the first snapshot;
  - add a file directly on the storage side and see it in the next snapshot;
  - convert an old repository folder;
  - turn an encrypted folder into a plain one.
- Bring the stack down and prune what you built.
- Mind the RAM (about 2.5 GB).

## Docs
- `docs/design/open-layout.md`.
- AGENTS.md: the new layout, with the old formats marked as kept for reading and conversion.
- README: the user-facing options and how to adopt a Nextcloud folder.
- `RELEASE_NOTES.md`: one bullet.
- Screenshots of the changed folder form, sent to the user.

When you're done, or stopped at a clean step, follow "Finishing" and "Waking the orchestrator" in common.md. The orchestrator's ref changes on every restart, so find it by id `350c2166` with `claude agents --json`.
