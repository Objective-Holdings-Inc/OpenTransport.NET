# Contributing to OpenTransport.NET

1. Read `AGENTS.md` (the binding contract), `CONTEXT.md` (vocabulary) and `DESIGN-LOCK.md`
   (decisions that change only with the owner's say-so).
2. Build and test: `dotnet tool restore`, `dotnet csharpier check .`, `dotnet build`, `dotnet test --max-parallel-test-modules 1`.
3. Public API changes update `PublicAPI.Unshipped.txt` in the same change.
4. Behaviour that two languages must share starts as a change to the `OpenTransport` spec repo.
5. Reviews are done by maintainers and their review agents; there is no automated review bot.
   A change merges after the local gates are green and the review ledger approves it; findings are
   fixed in the change (`AGENTS.md`, "Findings are fixed, not deferred").
6. Licence: MIT. By contributing you agree your contribution is MIT-licensed. No commercial or
   community-licensed test dependency is allowed in any Objective-Holdings repository; the gate
   enforces it. Check it with `dotnet Scripts/BannedTerms.cs --packages-only` (no secret needed;
   exit 0 clean, 1 a banned package with `file:line`, 2 an error). The full gate,
   `dotnet Scripts/BannedTerms.cs`, also needs `OT_BANNED_TERMS` set. The scan itself is checked by
   `Scripts/banned-packages-selftest.sh`.
7. Before the first commit in a clone or worktree, run
   `git config user.email noreply@git.objective.holdings` (keep your configured name); every commit's
   author and committer email must be that address (CI still accepts `noreply@objective.holdings`,
   the earlier one).
