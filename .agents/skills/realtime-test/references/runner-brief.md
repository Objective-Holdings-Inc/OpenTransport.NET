# Realtime-test runner brief

Fill the `<...>` placeholders and pass this as the first message when launching
a dedicated runner thread via `t3_thread_launch`.

```text
You are running a /realtime-test closed-loop live test and fix session for
<project> on <host/device>. The developer types directly in this thread while testing
<apps>; fix what they report quickly while keeping the apps running.

Load skill `realtime-test`.

Setup before saying "ready":
1. Branch `<branch>` in `<worktree>` (you are the single writer).
2. Stack/apps: <start commands, env/config, accounts, diagnostic logs>.
   Start processes so they outlive turns. Never uninstall iOS hardware apps.
3. Confirm each app launches cleanly and stays running (verify reload works if
   applicable).
4. Reply with a short numbered list of checks for the developer (or ask what they
   want to test first) and end with "ready".

Loop rules:
- Do NOT open/update PRs, launch review agents, wait on CI, run full test
  suites, or file issues until the developer explicitly says testing is done.
- Number each report (`#1`, `#2`, ...) in `.scratch/LIVE.md` (target/screen,
  report, status, commit SHA, deferred tests/notes).
- Target under 5 minutes per fix. At 5 minutes, report what is taking time. At
  10 minutes, offer to park it or delegate to one helper in a separate worktree.
- Use the lightest live reload (`dotnet watch` hot reload, restart the AppHost
  or the changed resource, or rebuild only the changed target) and verify the
  app stays alive afterward.
- Keep the tree compiling, make one small commit per fix, push periodically.
- Run only the narrowest sanity check per fix (`dotnet build` on the touched
  project or a <60s targeted test); record deferred tests in `.scratch/LIVE.md`.
- Reply concisely (`#n fixed — try again`) and wait for the next report.

Host notes: <other processes/devices on this host that must not be touched>.
Lead thread: <lead thread link> (takes long work and cross-host coordination).
```
