# Contributing to OpenTransport.NET

Contributions are welcome. This project is source-available under the Objective Holdings Source-Available License 1.0
(`LICENSE.md`). It is not open source, and that changes a few things about how you contribute. Please read this page
before you open a pull request.

## The short version

1. Open an issue first for anything larger than a small fix, so we can agree on the approach.
2. Fork the repository with GitHub's Fork button, make your change on a branch, and open a pull request.
3. Tick the CLA box in the pull request description (the last section of this page). We cannot merge anything without it.
4. Delete your fork (or make it private and stop using it) within 30 days after your last pull request from it is merged
   or closed.

## Your fork is temporary

The license forbids forks, with one exception: a fork whose only purpose is to send us a contribution (LICENSE.md,
Section 4.2). That fork must follow these rules:

- Use it only to prepare, test and submit pull requests to this repository.
- Open your pull request within 90 days after you create the fork, or delete the fork.
- Do not use it, or anything in it, in production or in your own product, and do not publish packages or binaries from it.
- Delete it, or make it private and stop using it, within 30 days after your last pull request from it is merged, closed
  or rejected, or straight away if we ask.

If you need a fix in your product before we merge it, the license lets you keep a private patch for a defect, a security
issue or a build problem (LICENSE.md, Section 3.4). Please still send it to us.

## Contributor License Agreement

Every contribution is made under the Objective Holdings Contributor License Agreement 1.0 (`CLA.md`). In short: you keep
your copyright, and you give Objective Holdings Inc. a permanent, broad license to use, change, sublicense and relicense
your contribution, including in paid commercial licenses. Read the full text before you agree.

- **Individuals:** tick the CLA box in the pull request description (the last section of this page). If the box is missing, comment on the pull request:
  "I have read the Objective Holdings CLA 1.0 and I agree to it."
- **If you contribute as part of your job:** your employer may own your work. Ask your employer to sign the corporate
  CLA (the signature block and Schedule A in `CLA.md`) and email it to `licensing@<DOMAIN — PLACEHOLDER, James to fill>`
  before you open the pull request.
- One agreement covers all your future contributions to every Objective Holdings repository.

## What you may include

- Your own original work.
- Third-party material only under MIT, BSD-2-Clause, BSD-3-Clause, Apache-2.0, ISC, Zlib, Unicode-3.0 or CC0-1.0, and
  only if you name its source, owner and license in the pull request and add it to the repository's third-party
  notices. Keep its original license header and do not add our file header to it.
- Nothing under GPL, LGPL, AGPL, MPL, EPL, CDDL, EUPL, SSPL, Creative Commons share-alike or non-commercial terms, the
  Business Source License, or any other source-available or proprietary license.
- Code written with AI tools only if you have reviewed it and the tool's terms let you contribute it (CLA Section 6.4).

## How to make a change

1. Read `AGENTS.md` (the binding contract), `CONTEXT.md` (vocabulary) and `DESIGN-LOCK.md`
   (decisions that change only with the owner's say-so).
2. Build and test: `dotnet tool restore`, `dotnet csharpier check .`, `dotnet build`, `dotnet test`.
3. Public API changes update `PublicAPI.Unshipped.txt` in the same change.
4. Behaviour that two languages must share starts as a change to the `OpenTransport` spec repo.
5. Reviews are done by maintainers and their review agents; there is no automated review bot.
   A change merges after the local gates are green and the review ledger approves it; findings are
   fixed in the change (`AGENTS.md`, "Findings are fixed, not deferred").
6. Licence: the repository is source-available under `LICENSE.md`; every contribution is made under the CLA (`CLA.md`, see above). No commercial or
   community-licensed test dependency is allowed in any Objective-Holdings repository; the gate
   enforces it. Check it with `dotnet Scripts/BannedTerms.cs --packages-only` (no secret needed;
   exit 0 clean, 1 a banned package with `file:line`, 2 an error). The full gate,
   `dotnet Scripts/BannedTerms.cs`, also needs `OT_BANNED_TERMS` set. The scan itself is checked by
   `Scripts/banned-packages-selftest.sh`.
7. Before the first commit in a clone or worktree, run
   `git config user.email noreply@objective.holdings` (keep your configured name); every commit's
   author and committer email must be that address.
8. Add the file header to every new source file you write (not to third-party files):

   ```text
   // Copyright (c) 2026 Objective Holdings Inc.
   // SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
   // Source-available, not open source. Use is subject to LICENSE.md in the repository root.
   ```

   Shell, YAML and TOML files use `#` instead of `//`; XML and MSBuild files use the same three lines inside
   `<!-- -->`. A file with a `#!` line keeps it first, and the header follows it.
9. Keep each pull request to one change, with tests that prove it. Submitting a pull request does not oblige us
   to review, merge or credit it.

## Security issues

Do not open a public issue for a security vulnerability. Report it privately as `SECURITY.md` describes.

## Pull request description

Describe your pull request with these headings and tick the boxes:

```markdown
## What and why

<!-- One change. Link the issue. -->

## Third-party material

<!-- None, or: source, owner, license, and the notices entry you added. -->

## Contributor License Agreement

- [ ] I have read the Objective Holdings Contributor License Agreement 1.0 (CLA.md) and I agree to it for this and
      all my future contributions. If I contribute for an employer, my employer has signed the corporate CLA.
- [ ] My fork exists only to make this contribution. I will delete it (or make it private and stop using it) within 30
      days after my last pull request from it is merged or closed.
```
