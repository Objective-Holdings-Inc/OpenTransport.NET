# OpenTransport.NET contract

This is the binding contract for everyone working in this repository, human or agent. Closer files
win on detail; nothing here is weakened by a child file.

## NO HACKS (binding, not negotiable)

Hacks are never allowed. If you cannot fix the actual problem, stop and report the full story to
your human: what you tried, the root cause (file:line, log line, command output), the evidence, why
you cannot fix it, the options you see, and ask for help. Never ship, run or leave behind a
workaround.

Examples of hacks: swallowed or ignored exceptions; disabling or relaxing a check, guard, analyzer
rule, test or certificate validation; sleeps and retry loops that hide a race; hard-coded ids, ports
or paths; reflection or `UnsafeAccessor` into runtime internals; lenient readers that accept a
second wire form; configuration points in serialization; copies of third-party code without its
licence header and an entry in `THIRD-PARTY-NOTICES.md`; special cases for tests in product code;
killing processes you did not start.

## What this repository is

The .NET implementation of OpenTransport: the strict serialization (MessagePack and JSON, generated
from the catalog and contract types, no options), the server pipeline, the client and the
generators. The language-neutral contract (spec, slot table, vectors, conformance, draft matrix)
lives in the sibling repository `OpenTransport`; this repository pins a spec tag and passes its
vectors. The spec commit its tests expect is in `build/spec-pin.txt`, and the counts of spec files that the tests
keep (the cases of `refusals.json`) hold for that commit: move the pin and those counts in one change. The QUIC
layer lives in `OpenTransport.Quic`.

## Rules

1. **Spec first.** Behaviour every language shares starts as a change to `OpenTransport` (spec text,
   vectors, scenario). This repository implements it and proves it with the shared vectors.
2. **No serialization configuration (OpenTransport design lock D10, D13, D16).** No options,
   resolvers, converters, naming policies, contexts, switches or attributes that alter a wire form;
   readers refuse every form but the one.
3. **Anti-slop.** No filler layers, no helper whose only job is to forward a call with the same
   signature, no speculative abstraction. Put `[EnumeratorCancellation]` on the public iterator.
4. **Anti-complexity.** The smallest change that matches the existing pattern.
5. **Evidence first.** Prove behaviour with a test that fails without the change; a test run that
   reports no test count is a failure. Wire behaviour is proven by the shared vectors.
6. **Public API visibility.** `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` change in the same
   PR as the code that changes the surface.
7. **Naming and style.** Microsoft C# naming: PascalCase types, members, `static readonly` and
   constants where the compiler allows; camelCase locals; `_camelCase` private instance fields.
   CSharpier formats; warnings are errors.
8. **Native AOT.** Every library project is AOT and trim compatible (`IsAotCompatible` is on for
   `src/`); no reflection, source generators instead; `tests/AotSmoke` is published with
   `PublishAot` and run. Libraries expose extension-method setup so they build into other projects.
   The generator projects (`netstandard2.0`, they run inside the compiler) are exempt from the AOT and trim analyzers; the code
   they emit is not, and `tests/AotSmoke` runs it published.
9. **No product, tenant or personal names** in files, tests or commit messages
   (`dotnet Scripts/BannedTerms.cs`; the pattern comes from `OT_BANNED_TERMS`).
10. **No commercial or community-licensed test dependencies** in any Objective-Holdings repository
    (for example `FluentAssertions`); `dotnet Scripts/BannedTerms.cs` enforces it, first and with no
    secret needed (`--packages-only` runs that scan alone).
11. **No secrets** in the repository, ever. Publishing uses nuget.org trusted publishing; the only
    stored key, if any, is the fallback environment secret of the release train (`docs/release.md`),
    never a repository or organization secret. Agents never create registry accounts or keys.

## Git identity (before the first commit in any new clone)

Run `git config user.email noreply@objective.holdings` in every clone and worktree you use before
your first commit. Keep the configured name. Every commit's author and committer email must be that
address; CI fails otherwise, and no personal email address belongs in any file.

## Commands

```text
dotnet tool restore
dotnet csharpier format .
dotnet build
dotnet test
dotnet Scripts/BannedTerms.cs
```

Large builds and test runs on a shared machine go through that machine's slot runner; never run more
than one heavy job per agent.

## Review

Internal and agent-driven: a quality review (`ot-review-quality`) and a security review
(`ot-review-security`, on a different and stronger model) per PR; ledgers are posted as COMMENT
reviews. No GitHub review bot, no Copilot review. Round 1 is a full review, round 2 re-checks the
fixes, after that only blockers hold a merge and everything else becomes an issue. A change merges
after green local gates and an APPROVE ledger.

## Process hygiene

Keep a ledger of every process you start (PID, what, why); tear everything down when the task ends
and list what you started, stopped and left running in your report.

**No registry credential on an agent host.** An agent host never holds a login or an API key for a package
registry (NuGet, pub.dev or any other) or a token that can create a release. Packages are published only by the
release workflow, in a protected environment that a human approves, or by the owner by hand. Reviewers and helper
agents are read-only: they never run a command that writes to a remote (publish, login, token, push, release,
workflow dispatch, a write through the GitHub API). Run any command that can publish only with its dry-run flag. A
brief that says so enforces nothing; the absence of the credential does (a read-only reviewer once published a
package with a stored login).

## Releases

`main` is development and never publishes. A release is one train of five repositories packed at
the commits of `build/release-pins.txt` under one version:
`beta` publishes `X.Y.Z-beta.N`; `production` is only ever fast-forwarded to a commit that already
carries a beta tag and publishes `X.Y.Z`. Nothing reaches nuget.org without the approval of the
`nuget-publish` environment; `docs/release.md` has the procedure, the dry run and the rollback.
GitHub Actions are disabled on this repository by the owner until he switches them on; every gate
runs locally.

## Agent skills (process config — not coding MUSTS)

Matt Pocock–style process skills live under `docs/agents/` (`README.md` index). Specs and tickets
are GitHub issues (`issue-tracker.md`). After grilling, `/to-spec` publishes the issue and
`/to-tickets` creates tickets; title work `#N`. PR review: skills `ot-review-quality` and
`ot-review-security` (internal; never watch GitHub Actions; never assign `@copilot`, never
comment `@copilot`). Not a substitute for the coding MUSTS above.
