# Releasing the OpenTransport packages

One release is one **train**: the packages of five repositories, packed at pinned commits under one version, checked
as a set, attested, and pushed to nuget.org in dependency order after one approval click. Nothing in this repository
publishes without that click, and the dry run publishes nowhere.

Nothing has been published yet. [adoption.md](adoption.md) says how to build the packages locally until the first
release exists.

## What is released

| Repository | Pinned in | Packages |
| --- | --- | --- |
| OpenTransport (spec) | `build/release-pins.txt` | `OpenTransport.Validation`, `OpenTransport.Validation.Testing` |
| OpenTransport.Quic | `build/release-pins.txt` | `OpenTransport.Quic.Native`, `OpenTransport.Quic`, `OpenTransport.WebTransport` |
| OpenTransport.NET (this one) | the commit that carries the pins file | `OpenTransport.Serialization`, `OpenTransport.Serialization.Generator`, `OpenTransport.Server.Generator`, `OpenTransport.Session`, `OpenTransport.Session.AspNetCore`, `OpenTransport.AGUI`, `OpenTransport.Session.WebTransport`, `OpenTransport.OpenApi`, `OpenTransport.Session.WebSocket`, `OpenTransport.Session.Rest`, `OpenTransport.Session.StackExchangeRedis`, `OpenTransport.ClientGenerator` |
| OpenSerializers | `build/release-pins.txt` | `OpenSerializers.Json` |
| OpenEndpoints | `build/release-pins.txt` | `OpenEndpoints.Abstractions`, `OpenEndpoints`, `OpenEndpoints.AI`, `OpenEndpoints.FluentValidation`, `OpenEndpoints.Generator`, `OpenEndpoints.Build`, `OpenEndpoints.Merge`, `OpenEndpoints.Merge.Build`, `OpenEndpoints.Merge.Tool`, `OpenEndpoints.Merge.Yarp` |

`build/release-packages.txt` is the exact list and the order (the table above is that file, regrouped): 28 packages,
checked by packing them into a scratch folder. Two rules keep it exact. A project under `src/` that is packable and not
on the list fails the release, so a new package cannot be forgotten. Every listed id must sit under a reserved prefix
(`OpenTransport.`, `OpenEndpoints.`, `OpenSerializers.`, or exactly one of those names without the dot): a key scoped to
the prefixes is refused for any other id, and the train would stop half way with every version number burned.

Twenty-four of the 28 packages carry a symbols package (`.snupkg`, portable PDB with Source Link): NuGet sends a `.snupkg` that sits next
to its package when the package is pushed (documented behaviour of `dotnet nuget push`; the tests push to a folder feed
and do not exercise it). Four cannot: `OpenTransport.Quic.Native` (content only) and the three analyzers
`OpenTransport.Serialization.Generator`, `OpenTransport.Server.Generator` and `OpenEndpoints.Generator` (no library), for which `dotnet pack` fails with
NU5017; the fourth column of `build/release-packages.txt` says which. The script passes `IncludeSymbols`,
`SymbolPackageFormat=snupkg` and `ContinuousIntegrationBuild=true` on the command line, so no `Directory.Build.props`
of the five repositories changes. Source Link comes from the .NET SDK and the `origin` remote of each checkout, which
is GitHub in the workflow.

The version is one string for every package. It is derived from the file `VERSION` and the tags of this repository:

| Channel | Version | Tag |
| --- | --- | --- |
| beta | `X.Y.Z-beta.N`, N one above the highest `vX.Y.Z-beta.*` tag | `vX.Y.Z-beta.N` |
| production | `X.Y.Z`, from a commit that already carries a `vX.Y.Z-beta.*` tag | `vX.Y.Z` |

Every dependency between packages of the family (`OpenTransport.*`, `OpenEndpoints.*`, `OpenSerializers.*`) is
exactly that version. There are no floating versions, and a consumer pins the one version for all of them.

## The pieces

| File | Job |
| --- | --- |
| `build/release-pins.txt` | the commit of each of the other four repositories. The spec and Quic lines must equal `build/spec-pin.txt` and `build/quic-pin.txt` |
| `build/release-packages.txt` | the packages, in the order they are packed and pushed |
| `Scripts/ReleaseTrain.cs` | every rule: `plan`, `check`, `pack`, `verify`, `push`, `licence`. Runs the same on a developer machine |
| `.github/workflows/release.yml` | runs the script; adds the checkouts, the approval, the attestation and the release |
| `tests/OpenTransport.ReleaseTrain.Tests` | the tests of the script, in `dotnet test` |

What the script checks, and where it stops the run:

- `plan`: the trigger is a closed set (a push to `beta` or `production`, or a dispatch with a channel and a mode);
  a publish runs only from the branch of its channel; `VERSION` is three numbers; a beta is refused once
  `vX.Y.Z` exists; a production run needs a `vX.Y.Z-beta.N` tag on its commit; the pins file names the five
  repositories once each with full commits and agrees with the two pin files; and (the workflow passes the nuget.org
  flat container as `--published-source`) no listed package already exists there at the planned version. A version that
  is partly published is spent: a new run, or Re-run all jobs, on other commits is refused at the plan instead of
  resuming onto packages built from other commits. `publish` repeats the check right before the first push (not on a
  resume), after the approval wait.
- `check`: each of the five checkouts is clean (untracked files included, ignored files not), sits on its pin, and
  the pin is an ancestor of `origin/main` of its repository. This repository's own commit must be an ancestor of its
  `origin/main` too, so a release, a dry run included, is cut from a commit in the history of `main`. `pack` runs
  `check` before it packs and again after, so a build that dirtied a checkout fails the run.
- `pack`: stages the native libraries of `OpenTransport.Quic.Native` with the scripts of OpenTransport.Quic
  (`FetchNative.cs` for Windows, `BuildMsQuic.cs` for macOS, built from the pinned source), refuses a macOS library
  whose SHA-256 is not the one `eng/msquic.json` of OpenTransport.Quic pins for the toolchain that built it, then
  `dotnet pack` of each listed project in order with the one version (`OpenTransport.Quic.Native` with `-p:RequireMacOsAsset=true`), then
  `verify`, a comparison of `runtimes/osx-arm64/native/libmsquic.dylib` inside the `.nupkg` with the SHA-256 that
  passed the pin check, the manifest (the commits, the SHA-256 of each file and the tools that built
  `libmsquic.dylib`, as the pin check accepted them), and the
  consumer smoke of `Scripts/PackAll.cs`. The smoke restores `OpenTransport.*` from the folder only and builds and runs
  the Notes sample against `OpenTransport.Session.WebTransport`, `OpenTransport.Session`, `OpenTransport.Serialization`,
  the generator analyzer and the `opentransport-gen` tool. The OpenSerializers and OpenEndpoints packages are checked
  by their nuspec in `verify` and are not built by a consumer (OpenTransport.NET#118). The job `pack` runs on a Mac,
  so the job `smoke` runs the same consumer smoke again on Linux, on the packages `pack` uploaded, with the system
  `libmsquic`; `publish` needs both.
- `verify`: the folder holds exactly the listed packages at the version (and the symbols packages the list asks for)
  and nothing else, no sub-folder; each nuspec has the listed id and the version; every dependency inside the family
  is at the version and is listed before its dependent; no dependency outside the family is empty, a prerelease or a
  floating range. It does not check which third-party packages are depended on.
- `push`: runs `verify` again, then `dotnet nuget push` in list order with the key from the environment variable
  `NUGET_API_KEY`. A key is never printed. A version that is already on the source fails the run; only `--resume`
  skips the packages that are already there. `--dry-run` starts no process and needs no key.
- `licence`: the licence guard of the publish path. It fails while `LICENSE.md` or `CLA.md` is missing from a checkout, or
  a licence text of a checkout (`LICENSE.md`, `CLA.md`, `SPEC-LICENSE.md`) or of a package (`LICENSE.md`,
  `SPEC-LICENSE.md`, `README.md`, the nuspec) still holds the word `PLACEHOLDER` or `DRAFT, not yet in force`. The
  workflow runs it after `pack` and before the upload, only when the run publishes, so a dry run does not run it and a
  publish stops before the approval click. `push` without `--dry-run` runs the package part of the same scan before
  it pushes anything. Until the five repositories carry their final `LICENSE.md` and `CLA.md` (no placeholder, no draft
  notice) and their pins in `build/` point at those commits, every publish fails here by design.

## Cutting a release

1. Re-pin the macOS toolchain first, when `eng/msquic.json` of OpenTransport.Quic does not pin the toolchain of the
   runner `macos-26`. Until it does, `pack` refuses the library, so the dry run (step 3) and a release are refused too.
   As of this change the one toolchain pinned there is `cmake version 3.22.1-g37088a8`. The runner's toolchain has not
   been compared with it by a run; the runner image's software list suggests it differs, so expect the first dry run
   after this change to be refused until the re-pin is done. The workflow `msquic pin` runs only once it is on the
   default branch, so this is the first action after the change merges:
   1. Run the workflow `msquic pin` (`.github/workflows/msquic-pin.yml`, manual only) on `main`. It builds the library
      twice on the runner with the OpenTransport.Quic commit of `build/quic-pin.txt`, fails if the two differ, and
      prints the toolchain, hash and size, also in the run's summary.
   2. In OpenTransport.Quic, add that entry to `macos.reproducible` of `eng/msquic.json` and merge it.
   3. Here, move `build/quic-pin.txt` and the OpenTransport.Quic line of `build/release-pins.txt` to that commit, in
      a pull request. The pinned OpenTransport.Quic commit must be one that has `Scripts/BuildMsQuic.cs`:
      `pack` fails on an older pin.

   If a pinned toolchain gives another hash, `BuildMsQuic.cs` at the pinned commit fails by itself: `pack` refuses the
   library, and the first build of `msquic pin` fails the same way, so `msquic pin` prints no entry. The failure message
   gives the hash and size the build made. A second entry for the same toolchain does not help, because the script
   requires equality with every pinned entry of that toolchain. The release then waits until a change to
   `eng/msquic.json` of OpenTransport.Quic changes the entry for that toolchain; then step 1.3 applies again.
   This document does not say who makes that change.
2. In a pull request, set the commits in `build/release-pins.txt` to the commits to release (and move
   `build/spec-pin.txt` and `build/quic-pin.txt` in the same change when the spec or Quic line moves), and raise
   `VERSION` when a new version starts. Merge it into `main`.
3. Run the dry run (below) on `main` and read the summary of the run.
4. Fast-forward the branch `beta` to that `main` commit and push. For a production release, fast-forward
   `production` to the commit that carries the beta tag you promote.
5. The workflow `release` runs `pack` (plan, checkouts, pack, verify, smoke) on a Mac and `smoke` on Linux, then waits
   at the environment
   `nuget-publish`. The run summary shows the version and the five commits.
6. The reviewer of the environment reads the summary and approves, or rejects. Only the approval starts `publish`.
7. `publish` verifies the folder, attests build provenance for each package, gets a key (see the setup), runs `push`
   and sends the packages in order. Then `release` creates the tag and the GitHub release in this repository, with the
   packages and the manifest attached.

A push to `beta` that should not release is rejected at the approval and leaves nothing behind: no package, no tag, no
attestation. One release runs at a time. A second cut waits behind a run that waits for approval and a third replaces
the second, so do not cut while one is pending. A dry run has its own concurrency group and never waits for a cut.

To check a released package: `gh attestation verify <file> --repo Objective-Holdings-Inc/OpenTransport.NET
--signer-workflow Objective-Holdings-Inc/OpenTransport.NET/.github/workflows/release.yml`.

## The dry run

A dry run packs, verifies and smoke-tests the packages and pushes nothing anywhere. It attests nothing either: a
provenance record is public and permanent, so the attestation is made by `publish` after the approval. Run it with `gh`
signed in:

```text
gh workflow run release.yml --ref main -f channel=beta -f mode=dry-run
gh run list --workflow release.yml --limit 1
gh run watch <run id>
```

The jobs `pack` and `smoke` run; `publish` and `release` are skipped. Until the runner's toolchain is pinned, `pack`
refuses the macOS library and the dry run stops there: the re-pin is step 1 of [Cutting a release](#cutting-a-release). The `packages` artifact holds the exact files a publish
would send. The attestation step and the key request are first run by the first publish, before any package is sent:
if one fails, nothing was pushed and the job can be run again.

Locally, on a Mac arm64 with the Xcode command line tools and CMake on `PATH`, with the five repositories checked out
at the pins as clean detached worktrees (a checkout whose commit is
not an ancestor of its `origin/main` is refused, so fetch it first):

```text
dotnet Scripts/ReleaseTrain.cs plan --net . --event workflow_dispatch --ref refs/heads/main --channel beta --mode dry-run
dotnet Scripts/ReleaseTrain.cs pack --version 0.1.0-beta.1 --net . --spec ../OpenTransport --quic ../OpenTransport.Quic \
  --serializers ../OpenSerializers --endpoints ../OpenEndpoints --output /tmp/train
dotnet Scripts/ReleaseTrain.cs push --version 0.1.0-beta.1 --net . --packages /tmp/train --dry-run
```

## One-time setup (the owner)

The agents that wrote the workflow do not create accounts, keys or settings. The five repositories are public and
Actions are on. Do the steps below once, in order, before the first publish; a step that says "check" is met when the
screen already shows it. Where a screen differs from a step, stop and read the screen.

Why these settings. The environment `nuget-publish` is the approval click, and the nuget.org policy accepts a key
only for that environment of this repository and workflow file, so a modified workflow on another branch or
environment gets none. The deployment branches `beta` and `production` keep a workflow on any other branch from asking
for the environment at all. Administrator bypass is off, or an administrator could publish with no review.
"Prevent self-review" stays off because one person cuts and approves; with it on, no release could be approved. The
only key that may exist is the fallback environment secret of `nuget-publish`; a key as a repository or organization
secret would be readable by every workflow of that repository, so none may exist. The version of a release comes from
the tags, so a stray tag would change the next version, and the tag rule keeps people from making one. The four
other repositories publish nothing (their workflows only build, test or tag): never create a `beta` or `production`
branch in the spec repository from a commit older than the one that removed its publish step (OpenTransport#67). The
rulesets do not require a pull request on `beta` and `production`: with one maintainer, the approval click is the gate;
add that rule when a second person gets write access, because a push to `beta` starts a cut and a changed workflow
file is not checked by the nuget.org policy.

1. nuget.org: sign in at <https://www.nuget.org/> as the user, or open the organization, that will own all the
   packages. Its profile name is the value of step 8.
2. nuget.org: reserve the three id prefixes `OpenTransport.`, `OpenEndpoints.` and `OpenSerializers.` by the mail
   described at <https://learn.microsoft.com/nuget/nuget-org/id-prefix-reservation>, and wait for the acceptance.
   Whether the reservation of `OpenEndpoints.` also covers the id `OpenEndpoints` is not known; step 10 names it
   explicitly.
3. GitHub: open <https://github.com/Objective-Holdings-Inc/OpenTransport.NET/settings/environments> and open
   `nuget-publish` (create it if it is missing).
4. In `nuget-publish`: check that Required reviewers lists the owner only (add the owner and Save protection rules
   if not).
5. In `nuget-publish`: clear "Allow administrators to bypass configured protection rules", Save protection rules.
6. In `nuget-publish`: check that "Prevent self-review" is cleared.
7. In `nuget-publish`: check that Deployment branches and tags is "Selected branches and tags" with exactly two rules,
   ref type Branch: `beta` and `production`.
8. In `nuget-publish`: Environment variables, Add variable, name `NUGET_USER`, value the nuget.org profile name of
   step 1 (not an email address).
9. Open each of these pages and delete any secret named `NUGET_API_KEY` (the only secret that belongs in this
   repository is `BANNED_TERMS`):
   <https://github.com/Objective-Holdings-Inc/OpenTransport.NET/settings/secrets/actions>,
   <https://github.com/Objective-Holdings-Inc/OpenTransport/settings/secrets/actions>,
   <https://github.com/Objective-Holdings-Inc/OpenTransport.Quic/settings/secrets/actions>,
   <https://github.com/Objective-Holdings-Inc/OpenSerializers/settings/secrets/actions>,
   <https://github.com/Objective-Holdings-Inc/OpenEndpoints/settings/secrets/actions>,
   <https://github.com/organizations/Objective-Holdings-Inc/settings/secrets/actions>.
10. nuget.org: open <https://www.nuget.org/account/trustedpublishing> and add one policy ([the page that describes the
    fields](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)): owner the user or organization of step 1,
    repository owner `Objective-Holdings-Inc`, repository `OpenTransport.NET`, workflow file `release.yml` (the file
    name only), environment `nuget-publish`, scopes: publish new packages and publish new versions, package patterns
    `OpenTransport.*`, `OpenEndpoints*` and `OpenSerializers.*`.
11. GitHub: open <https://github.com/Objective-Holdings-Inc/OpenTransport.NET/settings/rules> and check that two
    rulesets are active: `protect-main-beta-production` (branches `main`, `beta`, `production`: restrict deletions,
    block force pushes) and `protect-version-tags` (tags `v*`: restrict updates, restrict deletions, block force
    pushes).

Only if trusted publishing is not available: skip steps 8 and 10 and instead add to `nuget-publish` the environment
secret `NUGET_API_KEY`, a Push key scoped to the three prefixes with the shortest expiry that fits. With neither the
variable nor the secret, `push` refuses before it sends anything. The secret is the fallback and is never echoed; once
trusted publishing works, delete the secret and revoke the key on nuget.org.

The tag ruleset does not restrict creation: the job `release` creates the tag with the workflow token, and a creation
restriction could refuse it (not tried). A stray `vX.Y.Z` tag stops betas, and a `vX.Y.Z-beta.N` tag on another commit
makes that commit promotable; only people with write access can create one.

The permissions of each job are the least that job needs. `id-token: write` is held by `publish` only (it needs the
token for the attestation and for the key); `contents: write` by `release` only; `pack`, which builds code of five
repositories, and `smoke`, which builds the sample, hold `contents: read`. Every step of `publish` can ask GitHub for an identity token, because the job
holds `id-token: write`; the key itself exists only in the environment of the push step, and the actions that run in
the job are pinned by commit. The third-party actions are pinned by commit with the version in a comment.
Move a pin by looking up the commit of the new tag with `gh api repos/<owner>/<repo>/git/ref/tags/<tag>` (a tag
that points at a tag object needs one more step to its commit) and checking it against the compare endpoint.

## Tags and releases

The workflow writes to this repository only, with its own `GITHUB_TOKEN`. The tag `vX.Y.Z[-beta.N]` and the GitHub
release live here; the release notes carry the manifest with the commit of each of the five repositories and the
SHA-256 of each file. The other four repositories get no tag from the workflow: it would need a stored token that can
write to four more repositories, and the spec repository already has release tags of its own. A maintainer who wants
a marker there makes it by hand from the manifest, for example
`git tag -a train/v0.1.0-beta.1 <commit> && git push origin train/v0.1.0-beta.1`.

The tag is created after the packages are pushed. If `release` fails, run that job again before the next cut: a new
cut would plan the same beta number from the tags, and its first `push` fails because the version exists, which is the
signal that the number is spent.

## Rollback

nuget.org never deletes a published version. What can be done:

- **Unlist** each package version of the release on nuget.org (the package page, Manage, Listed off, or
  `dotnet nuget delete` with the key, which unlists on nuget.org). An unlisted version still restores for anyone who
  pinned it. Unlist every package of the train: a consumer that mixes versions of the family is the failure the
  lockstep exists to prevent.
- **Deprecate** the versions with a message that names the next version.
- **Ship the fix as the next beta**: the number of a published version is burned. Create the tag of the spent number
  by hand (`gh release create` or `git tag` on the commit of that run) so that the next plan counts past it; do not
  reuse it.
- **A publish that stopped half way** (a failed push, a lost approval): re-run the failed jobs of the same run, not a
  new run and not Re-run all jobs (both plan again and are refused: the version exists). The packages come from the same artifact, and a re-run (attempt 2 or more) resumes: it skips what is
  already on the source and sends the rest in order. A new run with the same version fails on the first package that
  exists. If the tag was not created, run the `release` job again.

What cannot be undone: the id and version of a published package, its content in caches and mirrors, and the
attestation (it says what was built, even for a package that is later unlisted).

## Not covered

- Before the job `pack` moved to a Mac and the job `smoke` was added, the workflow was linted (`actionlint`, without
  `shellcheck`), every command it ran was run locally, with a real pack of the 23 packages of that time at the pins in
  scratch worktrees, and the job `pack` ran on GitHub (on Linux) in dry-run mode. The workflow as it is now has neither
  been linted nor run on GitHub. The jobs `publish` and `release` have never run: the approval, the attestation,
  `NuGet/login`, the push to nuget.org and `gh release create` are untested until the first publish.
- nuget.org lists a pushed version in its flat container after validation, which takes minutes. The two checks above
  read that list, so a run that plans or pushes within minutes of the end of a failed publish can still pass them; wait
  for the failed run's packages to show on nuget.org (or unlist them) before cutting again.
- The tests of the script run `dotnet nuget push` against a folder feed only. They do not show that a `.snupkg` goes
  with its package, or what nuget.org answers to a duplicate. The script tests run in CI on all three systems.
- The release runs on Linux, except the job `pack`, which runs on a Mac arm64 (`macos-26`). It packs the Windows
  `opentransport-msquic.dll` files, taking Microsoft's Windows `msquic` from the pin in OpenTransport.Quic, and builds the
  macOS `libmsquic.dylib` from the pinned source. The build is accepted on its source, flags and checks; OpenTransport.Quic
  pins its hash for some toolchains only, and `pack` refuses any other one, a dry run included (see below). Local builds
  and packs of OpenTransport.Quic are not held to this.
- The two builds of `msquic pin` run on one runner. They do not show that two machines with the same toolchain give the
  same file: OpenTransport.Quic's `docs/design/native-build-and-packaging.md` (section 4) marks that unverified. A hash
  pinned from one runner can therefore differ on another machine, and `pack` then refuses that library, as it refuses
  an unpinned one. The hash it prints is the one to compare with the pin; for a pinned toolchain with another hash, see
  step 1 of [Cutting a release](#cutting-a-release).
