Task C1 (server cleanup) of the ASync cleanup series. An orchestrator session runs the series one task at a time, with one worker session per task.

Read `docs/orchestration/cleanup/briefs/common.md` first and follow it throughout. Before your worktree exists, read it with `git -C /mnt/git/ASync show cleanup:docs/orchestration/cleanup/briefs/common.md`.

- **Worktree:** `/mnt/git/ASync/.claude/worktrees/task-c01`
- **Branch:** `task/c01-server`, based on the local `cleanup` branch.
- **Read:**
  - `plan.md`, sections "Survey findings" and "Task series";
  - in AGENTS.md: "Device provisioning", "Live events", the snapshot/plain-file browsing and download sections, alerts, usage, purge and maintenance.

## Goal
Make `src/ASync.Api` (and the small parts of Contracts/Core/Engine/Storage named below) shorter and plainer. The goal is one way to do each thing, with no leftovers for older clients. Behaviour for the current web UI, apps, agent and CLI stays the same.

## Scope
The survey line numbers date from 2026-12-07; check them before relying on them. Commit each step.

1. **Remove what nothing current uses.**
   - Unused routes:
     - the direct snapshot downloads `GET …/file`, `/zip` and `/merged` (`SnapshotsController.cs` ~62–75);
     - the direct plain download `GET files/download` (`PlainFilesController.cs` ~96);
     - `GET /api/purges/{id}` (`PurgesController.cs` ~25).

     Before deleting, grep the web UI, CLI, `ASync.Client.Core`, the apps and the tests. `scripts/smoke-snapshots.cs` uses the direct routes. Switch it to `download-link` and the ticket routes, or leave it broken for C2 (which retires it) and say so in your report.
   - "Runs an older ASync" branches and guesses for devices that don't report capabilities:
     - `DeviceBrowseService.cs` ~87;
     - `DeviceMediaService.cs` ~47;
     - `DeviceCollectionsService.cs` ~60;
     - `Hubs/SyncHub.cs` ~65;
     - `Contracts/Browse.cs` ~46;
     - `Contracts/Presets.cs` ~138.

     Make the capability fields required where every current client sends them. Check what the current agent and apps send, in `ASync.Agent*` and `ASync.App*`.
   - The interface method whose default throws `NotSupportedException` only to keep test fakes compiling (`DeviceBrowseService.cs` ~19). Implement it in the fakes instead.
   - Dead members:
     - `Repository.BlobCount`;
     - the `DeviceProvisioningService.ToDto(Device)` overload (inline it at its single caller);
     - `S3Backend.EnsureBucketAsync`/`GetMetadataAsync`, if only the tests use them. Move them into the tests.

     Keep `Packs.ReadHeader`: it's a format reader.
   - The "task NN", "M1/M2/M4-2" and "for now" comments across Contracts, Core and Api. Keep any comment that explains *why*; drop the history.
2. **One "ask the device for a list" service.**
   - Merge `DeviceMediaService` and `DeviceCollectionsService`, and their shared `Clamp`/`Cut`/`SaveAsync`, into one generic service, or one base plus two thin kinds.
   - Merge `MediaController` and `CollectionsController` into one controller.
   - Keep the routes the apps and web UI call. If the routes change, change every caller in the same commit.
3. **Shared download plumbing** for snapshots and plain files:
   - one folder-access helper or filter, replacing the two `WithFolderAsync` (owner check, refusal, mapping errors to HTTP);
   - one `ContentDisposition` helper, replacing `SafeFileName`/`Ascii`;
   - one download-ticket helper, replacing `SnapshotService` ~312 and `PlainFileService` ~324;
   - `BrowseRefusal` and `ServiceResult` each in their own file.
4. **`ServiceResult` with an error kind** (BadRequest / NotFound / Conflict / Forbidden as needed) and one `ToActionResult()`.
   - Replace the ~25 hand-written translations and the status codes chosen by comparing error strings (`FolderService.Conflict`/`AlreadyMember`, `AccountDeletionService.NotFound`).
   - Add one owner-lookup helper for the repeated `x is null || x.UserId != User.UserId()` → NotFound checks (Folders, Devices, Alerts controllers), with one consistent message.
   - Errors stay `{ message }`.
5. **Hosted services.**
   - One base class for the "enabled → first delay → scoped call → log → delay" loop, used by `AlertScheduler`, `MaintenanceScheduler` and `StorageHealthScheduler`.
   - Move `FolderBackendSweeper` into `HostedServices/`.
   - Give `CleanupService` a name that matches the others.
   - Unify the signal classes (`PurgeSignal`, `UsageScanSignal`) if one small type can serve both.
6. **Split `FolderService`** (678 lines) by job:
   - mapping (`ToDto`);
   - repository setup and creation;
   - device membership, including folders that devices add themselves;
   - maintenance.

   No class should end up a god-class again; keep the names obvious. Move DTO mapping that sits in controllers (`AuthController`, `UsersController`, `FolderStorageController`, `DevicesController`) next to the other mappers, if that makes it simpler.
7. **`Program.cs`.**
   - Move the registrations into `Add*` extension methods grouped as the current `// ── Section ──` comments are (core, usage, purge, alerts/push, auth with the JWT/OIDC events, rate limits). `Program.cs` should read top to bottom in about 60 lines.
   - One helper for the three fixed-window rate-limit policies.
   - Update CLAUDE.md's note "Program.cs registers everything by hand, grouped under `// ── Section ──` comments" to describe the new layout.
8. **Options.**
   - Each options class in its own file under `Options/`: `AlertOptions`, `SmtpOptions`, `UsageOptions`, `HealthOptions`, `UploadLimits`, plus new ones replacing the raw `IConfiguration` reads in `MaintenanceScheduler` and `JwtTokenService`.
   - Document every config section the server reads in `appsettings.Local.example.json` (and README's configuration table, if there is one). That includes Alerts, Health, Usage, Uploads, Push, Smtp, Quotas, Maintenance and `Storage:LocalRoots`.
9. **Small tidy-ups found along the way:**
   - `FolderStorageController` gets a primary constructor like the rest;
   - stream helper classes go together in one file, if they're spread for no reason.

   Don't move `LocalBackend` out of the Engine.

Out of scope:
- web UI changes, except a caller of a route you rename;
- app changes;
- scripts other than `smoke-snapshots.cs`;
- the migration chain;
- the repository format.

## Tests
- Update the tests for merged or removed code: `DeviceMediaServiceTests`, `SnapshotServiceTests`, `PlainFileServiceTests`, `Api/*`, and the fakes in `Fakes.cs`.
- Add tests for:
  - `ServiceResult.ToActionResult()` (each kind → its status);
  - the scheduler base (runs, survives an exception, stops when disabled).
- `dotnet test src/ASync.Tests` and `src/ASync.App.Tests` pass. The PostgreSQL/remote-back-end tests pass with the `async-test` containers up (see `CLAUDE.md`).

## Runtime check
1. `docker compose up -d --build`. Watch the RAM; stop other heavy work first.
2. Run `dotnet run scripts/smoke-devices.cs -- http://localhost:5100 admin admin-password` and `scripts/e2e-sync.cs` (see its header for arguments).
3. Open the web UI and confirm in the browser or with curl that:
   - Folders, Devices, Storage and Alerts load;
   - a snapshot file downloads through a download link.
4. Bring the stack down and prune what you built.

## Docs
- AGENTS.md: the Api project layout (services, hosted services, options, `ServiceResult`) and the removed routes.
- README.md: the configuration sections.
- `RELEASE_NOTES.md`: one bullet.

No UI, no screenshots.

When you're done, follow "Finishing" and "Waking the orchestrator" in common.md.
