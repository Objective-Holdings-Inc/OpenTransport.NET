---
name: ot-review-quality
description: Quality review of a change in this repo: correctness, tests that prove the change, anti-slop, public API discipline. Use for every PR before merge.
---

# Quality review

Review the diff against `AGENTS.md` and `DESIGN-LOCK.md`. Report findings with file:line, a
concrete failure scenario and the fix. Check, in order:

1. The change does what its description says and nothing more (no scope growth).
2. New behaviour has a test that fails without the change; the test asserts the one wire form
   and that every other form is refused where a wire form is involved.
3. No hack: no swallowed exception, no weakened assertion, no disabled analyzer or test, no sleep
   or retry that hides a race, no reflection, no hard-coded path or port.
4. Anti-slop: no wrapper whose only job is to forward a call with the same signature; no
   speculative abstraction; the smallest change that matches the existing pattern.
5. Public surface: every public change appears in `PublicAPI.Unshipped.txt` and the docs.
6. No product, tenant or personal names anywhere in the diff (`dotnet Scripts/BannedTerms.cs`).
7. Design lock: a change to a locked decision is a lock change (version bump, record, owner quote).

Output: a ledger posted as one COMMENT review (never a GitHub review bot, never Copilot):
APPROVE, or the numbered findings. Round 1 is full; round 2 re-checks the fixes only; after
that only blockers hold the merge and the rest is filed as issues.
