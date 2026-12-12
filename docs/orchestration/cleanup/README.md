# Cleanup series (C1–C7)

Started 2026-12-07. Goal: code improvements, UI unification, ease of use and removal of deprecated code. The app should be as minimal as possible and the code as plain in structure as possible. One orchestrator session runs the series, with one worker session per task. Task branches merge into the integration branch `cleanup`, and `cleanup` goes into local `main`.

| Path | What |
|---|---|
| `plan.md` | the agreed plan, the user's decisions and the task series |
| `briefs/common.md` | rules every worker follows |
| `briefs/task-cNN.md` | each task's brief |
| `reports/task-cNN.md` | each worker's final report |
| `notes/` | copies of the series' memory notes |
| `mockups/<view>/` | approved mockups (C4 web UI, C6 app) |
