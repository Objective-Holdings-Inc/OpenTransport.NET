---
name: realtime-test
description: "Start a closed-loop live test and fix session with the developer on running apps/devices without triggering PR, review, or CI loops until the developer says done. Use when the user types /realtime-test or asks for a live test/fix session."
disable-model-invocation: true
---

# Realtime live test and fix session

User-invoked closed-loop live testing session. The developer who invokes it tests running apps or
devices and reports what they see; the agent fixes each item live and fast until
the developer explicitly says testing is done.

## Core rule

While in `/realtime-test`:

- Do **not** create or update PRs.
- Do **not** launch independent review agents or wait on CI.
- Do **not** run full test suites or file new issues.
- Keep the apps running and stay in the tight test/fix loop until the developer
  explicitly declares testing done.

## Roles

- **Lead** (current thread): starts the session, handles long background work
  or builds off the runner, tracks cross-platform follow-ups, never interrupts
  the runner mid-fix.
- **Runner** (current thread for a single-host session, or a dedicated
  top-level thread the developer types into): owns the single branch/worktree and the
  running apps.

To launch a dedicated runner thread from an orchestrator/lead thread, fill
[references/runner-brief.md](references/runner-brief.md), call
`t3_thread_launch` on the test machine with `existing_worktree` or a new
worktree on that branch (passing `environmentId` if remote), and hand the developer
its `link`.

## Start (agent operates; the developer runs no scripts)

1. Confirm the single branch/worktree (one writer), target host(s) and
   device(s), apps/stack to start, and diagnostic logging (for example application
   logs plus native device logs).
2. Start the apps/stack so processes outlive turns (use a background/detached
   launch such as `dotnet watch`, the AppHost, or the host's heavy-job lane, if it has one).
   Never uninstall the iOS app on physical hardware; run over the existing
   install.
3. Give the developer a short numbered script of what to try (or ask what they want
   to test first) and say **"ready"**.

## The closed loop

- Maintain a live ledger at `.scratch/LIVE.md`:
  `# | target/screen | report | status | commit | deferred tests/notes`.
- Number each report (`#1`, `#2`, ...) and acknowledge in one line.
- Fix fast (target under 5 minutes):
  - At **5 minutes**, state what is taking time.
  - At **10 minutes**, offer to park the item in the ledger or hand it to one
    helper in a separate worktree while keeping the loop moving.
- Apply live with the lightest reload that takes effect:

  | Change | Make it live |
  | --- | --- |
  | C# / Razor / app logic | `dotnet watch` hot reload |
  | Startup, DI, source generators, server | restart the AppHost or the changed resource |
  | Native / out-of-process target | rebuild only the changed target and relaunch |

- Verify the app is still alive after each reload/restart; relaunch if it quit.
- Keep the tree compiling at all times; one small commit per fix; push
  periodically / at checkpoints.
- Per fix, run only the narrowest sanity check (`dotnet build` on the touched
  project or a targeted test under 60 seconds). Record any deferred test work in
  `.scratch/LIVE.md`.
- Reply concisely (`#n fixed — try again`) and wait for the developer's next report.

## Exit (only when the developer explicitly says testing is done)

1. Check `.scratch/LIVE.md` so every item is fixed or explicitly parked by
   the developer.
2. Run the deferred tests and the repo's short standard validation pass.
3. Move into the repo's normal PR, review, and merge loop (e.g.,
   `ot-review-quality` and `ot-review-security`).
4. Stop the background apps/servers started for the session.
