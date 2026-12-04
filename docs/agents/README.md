# Engineering skills process config (Matt Pocock workflow)

These files configure **how** skills such as `to-spec`, `to-tickets`, `triage`, `wayfinder`,
`domain-modeling`, and `grill-with-docs` publish and read work in this repository.

They are **not** the coding contract. Binding MUSTS live in root `AGENTS.md`.

The short pointer block skills expect is in root `AGENTS.md` under **## Agent skills**.

## Files

| File                                 | Purpose                                                            |
| ------------------------------------ | ------------------------------------------------------------------ |
| [issue-tracker.md](issue-tracker.md) | GitHub issues; `/to-spec` and `/to-tickets` publish; PRs name `#N` |
| [triage-labels.md](triage-labels.md) | Maps canonical triage roles to label strings                       |
| [domain.md](domain.md)               | How to consume `CONTEXT.md` / ADRs                                 |

## Important limits

- **Tracker is GitHub Issues.** Skills publish and fetch via `docs/agents/issue-tracker.md`.
- Re-run or edit setup only when switching issue trackers or restarting from scratch; day-to-day
  edits are fine in these files directly.
