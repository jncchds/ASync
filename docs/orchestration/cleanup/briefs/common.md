# Rules for every ASync cleanup worker session

This task is one of a series (C1 to C7) of cleanup tasks. One orchestrator session runs them one at a time, and each task gets its own worker session. Read this file before your brief and follow it for the whole task.

## The goal of the series
The user's words: *"code improvements, UI unification, ease of use, removal of deprecated parts of the code. I want the app to be as minimalistic as possible and the code to be as straight-forward in structure as possible."*

So:
- Fewer screens, options, buttons and lines of code.
- One way to do each thing.
- Plain structure that a reader can follow.

Cleanup tasks change no features beyond removing clutter. Don't add new features.

## Read first
- `docs/orchestration/cleanup/plan.md`: the agreed plan, the user's decisions and the task list.
- `docs/orchestration/cleanup/notes/`: how the series is run.
- `docs/orchestration/cleanup/reports/`: reports from earlier tasks.
- `AGENTS.md` (the design doc) and `CLAUDE.md` (the project's mandatory workflow).
- `docs/orchestration/notes/web-ui-style.md` (the UI family look) for UI tasks.
- Your global `~/.claude/CLAUDE.md`:
  - stay inside `/mnt/git/ASync`;
  - use the built-in tools before scripts;
  - run noisy commands through `node ~/.claude/tools/run.mjs`;
  - never use `pkill -f`.

## Product decisions (from the user)
- **Remove freely.** Remove clutter (rarely needed options, duplicate actions, redundant text) by your own judgement. List every removal in your report.
- **Compatibility only with the current code state.**
  - Remove code that exists only for older apps, agents, servers or older installs. That covers "older ASync" branches, throwing defaults for older agents, one-time migrations of old installs, and `?.`/`??` guards for fields the server always sends now.
  - The server, the web UI, the desktop agent and the phone apps all ship together from now on.
  - **Keep** the repository format on storage (`RepositoryConfig.Version` and its readers, FastCDC, the object layout, `EngineJson` shapes). AGENTS.md says it is permanent.
  - **Keep** the EF migration chain. Real databases exist, so don't squash it. New migrations are made only with `dotnet ef migrations add` (the tool is in `~/.dotnet/tools`).
- **Keep the automation channels** in the app heads (`Automation*.cs`). The smoke tests drive the shipped packages through them.
- **Labels and wording** are the same across web, app and CLI where they name the same thing.

## Git
- Work in a new worktree at `/mnt/git/ASync/.claude/worktrees/task-cNN`, on a new branch `task/cNN-<name>`.
  - Base it on the **local** branch `cleanup` (the integration branch), not on main:
    `git -C /mnt/git/ASync worktree add -b task/cNN-<name> .claude/worktrees/task-cNN cleanup`.
  - Then EnterWorktree with that path.
- Commit as you go, in focused commits, and push your branch at the end (`git push -u origin task/cNN-<name>`).
- Don't touch `main` or `cleanup`, don't open PRs and don't merge. Don't push tags, don't run `workflow_dispatch` and don't edit releases.
- Follow `CLAUDE.md`'s mandatory workflow:
  - build checks after every change (backend and frontend);
  - the version check-bump flow;
  - AGENTS.md and README.md updates for architectural changes.
- On versions: `VERSION` is 0.1.10 and its tag doesn't exist yet, so keep reusing it. Make sure its heading in `RELEASE_NOTES.md` carries today's date, and add **one** bullet per task (not per commit) that summarises what changed for users.
- iOS: `scripts/check-ios.sh` compiles the iOS head's C# on Linux. Run it whenever you touch shared app code. Don't push `ios-ci/**` branches; only C7 runs one macOS CI job.

## Machine limits
- 4 cores, only **about 2.5 GB RAM** plus swap, and about 19 GB free disk. Other projects' containers share the machine; they aren't yours to stop.
- Run one heavy thing at a time (one `dotnet build`/`test`, one Docker build). Check `free -m` and `df -h /` before Docker builds.
- Afterwards:
  - run `dotnet build-server shutdown`;
  - prune the images and build cache you created;
  - delete `bin`/`obj`/`node_modules` you no longer need if the disk runs low.
- The PostgreSQL test containers: `docker compose -f docker-compose.test.yml -p async-test up -d --wait`, then `eval "$(scripts/test-backends-env.sh)"`. Bring them down when done, and say in your report that you did.
- Never run the server outside Docker (`docker compose up -d --build`).

## Mockups first (C4 and C6 only)
Before changing the layout of a view:
1. Make a static HTML mockup with the real tokens, realistic data, in light and dark, at 1280 px and 390 px.
2. Render it to PNG with headless Chrome.
3. Send the PNGs with **SendUserFile (display: render)** and ask the user what to change.
4. Iterate until the user approves. Several views can go in one round. Wait for the answers: the user follows through Remote Control.
5. Save the approved PNGs and HTML under `docs/orchestration/cleanup/mockups/<view>/`, commit them, and only then implement.

After implementing, screenshot the real view at the same widths in both themes and send those too.

## Quality bar
- Behaviour stays the same apart from removed clutter. Keep the access checks: people's endpoints use `Roles.Users`, device endpoints use `Roles.Device`, and so on.
- Prefer deleting to wrapping. Don't add an abstraction unless it removes at least two copies of the same code.
- Keep the files' line endings. Keep comments short. Remove the "task NN", "M1"/"M2" and "for now" planning references in the code you touch.
- All tests pass. Update the tests that covered removed code: delete them or adjust them. Add tests for new shared helpers.
- No new build warnings.

## Finishing
1. Write `docs/orchestration/cleanup/reports/task-cNN.md` and commit it. Cover:
   - the branch and commits;
   - what changed (with a "Removed" list);
   - line counts before and after for the areas you touched;
   - test results with numbers;
   - what was verified at runtime and what was only compiled;
   - decisions made;
   - anything left open for later tasks.
2. Push the branch.
3. Send a short report to the orchestrator and wake it as described below.
4. **Don't remove yourself.** Leave your worktree, branch and session in place. Don't remove the worktree, delete the branch, exit, stop or archive the session, or run `claude stop`/`claude rm` on yourself. The orchestrator may send the task back, and it cleans up after the merge.

## Waking the orchestrator
Do this when you finish, and also when you stop because you're blocked. The orchestrator is the session named **"ASync"** (id `350c2166`, session id `350c2166-7902-4d4f-8014-c3f81fe62499`), with cwd `/mnt/git/ASync`.
1. Send your report to it with SendMessage. Many sessions are named "ASync", so take its row from ListAgents and use the name plus its `[ref]`. The ref changes when the session restarts (`765f5e`, then `406d4e`); find the row by id `350c2166` with `claude agents --json`. You can also reply to the `from` address of the orchestrator's messages to you.
2. Check that it's alive: `claude agents --json | jq -c '.[] | select(.id=="350c2166") | {state}'`.
   - It counts as not running if it's missing, if its state isn't working, idle or blocked, or if the SendMessage failed.
   - Only in that case, resume it with your report as its next prompt: `~/.claude/skills/start-code-session/start.sh /mnt/git/ASync --resume 350c2166-7902-4d4f-8014-c3f81fe62499 "Report from <your session name>: <your report>"`.
   - Never resume it while it's running, because that starts a copy.
