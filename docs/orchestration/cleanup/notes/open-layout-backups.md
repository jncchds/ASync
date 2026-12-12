---
name: open-layout-backups
description: "User's requirements (2026-12-07) for backups that keep the original folder/file structure (Nextcloud-friendly), optional encryption, conversion; still being discussed"
metadata:
  node_type: memory
  type: project
  originSessionId: 350c2166-7902-4d4f-8014-c3f81fe62499
  modified: 2026-12-07T20:06:19.465Z
---

The user asked for this on 2026-12-07, relayed first by session noproj-6a and then answered directly. It is still **under discussion**: no task series yet. The plan is to run it after the cleanup series ([[cleanup-orchestration]]).

**Requirements:**
- Add a "no encryption" option for Backup folders.
- Backups keep the original folder and file structure. History and previous versions go in a `.async` folder inside the backup.
- Whole-folder snapshots must stay.
- Encrypted folders keep the structure too, with file and folder names encrypted. The meta folders themselves keep their plain names.
- Existing (repository-format) backups can optionally be converted. There must also be a way to turn an encrypted backup into an unencrypted one.
- Phone photos (no folder structure) are laid out by type/date.

**Why:** the user wants easy conversion in both directions between an existing backup kept in Nextcloud (or similar) and ASync.

**The user's answers (2026-12-07, 21:00):**
1. One layout for every mode (Backup, Mirror, TwoWay). The repository format is kept only to read and convert old folders.
2. What an encrypted tree reveals (shape, file count, sizes, change times) is acceptable.
3. The plain tree is a straight copy, so it needs no dedup. Encrypted files should be deduplicated somehow. Versions and snapshots **must** be deduplicated. A likely design: the live tree as real files, with the history as a content-addressed, deduplicated store under `.async/` that reuses the repository's packs.
4. Files added on the storage side (for example by Nextcloud) become part of the snapshot.
5. The layout is configurable per folder (for example `{type}/{yyyy}/{MM}`), so phone folders can follow an existing Nextcloud scheme.

**How to apply:** the next step is a design doc, written and agreed before any code.
