# Task P1 report: the phones, tested on GitHub

Branch `task/p01-phones` (from `cleanup` at 3337a46).

## Fixed in the product
1. **Encrypted two-way and mirror folders downloaded nothing through the change log** (the iPhone's "0 down"; not iOS-specific).
   The log holds the storage's encrypted names; `FolderSyncer` treated them as plaintext paths. Only a full listing saw other
   devices' changes. Linux e2e missed it: its TwoWay folders use no encryption. Test:
   `RemoteChangeFeedTests.AnEncryptedFolder_ReadsTheLogsStoredNames` (fails without the fix).
2. **After a reclaim the app stayed "Offline"** until restarted: SignalR does not reconnect a connection the server closed.
   `SyncAgent` now connects again (all agents, not only phones). No unit test; checked by the iOS run's reclaim step.
3. **The restore list never said "this phone"** for open-layout snapshots, nor preselected the phone's own:
   `Repository.MadeBy`; test `SnapshotIdTests.MadeBy_…`.
4. **iOS: a File Provider domain still being added while signing out stayed** until the next launch. Found by reading the code
   after one failed run; the race itself was not reproduced, and that run's log does not prove it was the cause.
5. `Microsoft.Bcl.Cryptography` pinned to 10.0.16 (NU1903, a known vulnerability; it also broke "0 warnings").

## CI
- New `.github/workflows/android.yml`: APK, emulator (API 35, KVM), `scripts/smoke-android.sh`; on `android-ci/**`, tags,
  `workflow_dispatch`. About 20 minutes.

| Run | Commit | Result |
|---|---|---|
| iOS 48889123341 | 2093456 | 15 failed, all from the removed store move; two-way, background and calendars pass |
| iOS 48899675730 | b241a01 | 3 failed: fix 2 |
| iOS 48909373063 | before f1ef3cc | 2 failed: background time used up; domain after sign-out (fix 4) |
| **iOS 48916630407** | **f1ef3cc** | **passed, 143 checks, 84 min** |
| Android 48889374735, 48892244813, 48896041924 | | failed: the script, Pillow, and fix 3 |
| Android 48899074976, 48909373149 | | passed, 241 checks |
| **Android 48916630800** | **f1ef3cc** | **passed, 241 checks, 20 min** (metered-network checks included) |

Commits after f1ef3cc change only documents. The simulator cannot run real background tasks or deliver a silent push to a
suspended app; the test drives those code paths directly, as before.

## Changes to the smoke tests (what they now accept)
- Android: "Sync now" may answer "No changes since snapshot …" (the app had backed up by itself; the restore is still compared
  byte for byte). The app is brought to the front before permission questions. Pillow from PyPI.
- Android: if the emulator has no mobile network after a retry, the metered-network checks are **left out with a note**. A
  green run without them is possible: look for "no mobile network on this emulator".
- iOS: the store move into the app group was removed in fd8b8ba, so the test enrolls again and reclaims the earlier device.
- iOS: a background task that iOS ended early (slow runner) is run **once more**, with a note.
- iOS: sign-out waits until iOS has registered the domain.

## Removed
Nothing in the product. From the iOS test: the store-move check.

## Tests and checks
Build 0 warnings. ASync.Tests 707 passed, 153 skipped (no PostgreSQL/storage containers, so the API and back-end tests did not
run here). App.Tests 386 passed. `check-ios.sh` and `check-android.sh` pass.

## Open
- Linux e2e still has no encrypted TwoWay folder; adding one would have caught fix 1.
- After a reinstall and reclaim on iOS, a folder picked with the system picker must be chosen again (iOS's permission belongs
  to the old installation). The app says so.
- Android screenshots show "Phone docs" as Failing: most likely from the test switching All files access off; not confirmed.
- `ios-photos-web-albums-*` in `docs/screenshots` are old: the runs make no such picture.
